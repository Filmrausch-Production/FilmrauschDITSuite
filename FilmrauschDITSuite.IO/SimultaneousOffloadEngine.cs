using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.MHL;
using FilmrauschDITSuite.IO.Offload;

namespace FilmrauschDITSuite.IO
{
    /// <summary>
    /// Cinema-grade 1 -> N Simultaneous Camera Card Offload Engine.
    /// Reads each 8 MB chunk from the camera card ONCE and writes to all N target drives concurrently (Task.WhenAll),
    /// then performs parallel read-back checksum verification and writes ASC-MHL v2.0 receipts on every target.
    /// </summary>
    public sealed class SimultaneousOffloadEngine
    {
        private const int BufferSize = 8 * 1024 * 1024;
        private const long SafetyFreeSpaceBufferBytes = 64L * 1024 * 1024; // 64 MB headroom
        private readonly AscMhlGenerator _mhlGenerator = new();

        private static readonly HashSet<string> _videoClipExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mxf", ".mov", ".mp4", ".m4v", ".braw", ".r3d", ".ari", ".arx", ".crm", ".mts", ".m2ts", ".avi", ".mkv"
        };

        public OffloadPreFlightResult RunPreFlight(OffloadRequest request)
        {
            string relSub = OffloadTokenResolver.ResolveRelativePath(request);

            if (string.IsNullOrWhiteSpace(request.SourcePath) || !Directory.Exists(request.SourcePath))
            {
                return new OffloadPreFlightResult
                {
                    CanProceed = false,
                    ResolvedRelativeSubPath = relSub,
                    ErrorMessage = "Select an online Source Camera Card or folder first."
                };
            }

            var cleanedDests = request.DestinationRoots
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => Path.GetFullPath(d.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (cleanedDests.Count == 0)
            {
                return new OffloadPreFlightResult
                {
                    CanProceed = false,
                    ResolvedRelativeSubPath = relSub,
                    ErrorMessage = "Add at least 1 Destination Drive or folder."
                };
            }

            string sourceFull = Path.GetFullPath(request.SourcePath.Trim());
            var sourceFiles = FilterSelectedFiles(EnumerateSourceFiles(sourceFull), request.SelectedRelativePaths);
            long totalBytes = sourceFiles.Sum(f => f.Size);

            if (sourceFiles.Count == 0)
            {
                return new OffloadPreFlightResult
                {
                    CanProceed = false,
                    ResolvedRelativeSubPath = relSub,
                    ErrorMessage = request.SelectedRelativePaths.Count > 0
                        ? "No selected files match the source folder."
                        : "Source folder contains no files to offload."
                };
            }

            // Always validate batch target resolution (catches both regex collisions AND case-insensitive source collisions!)
            var (preflightTargetMap, renameVal) = RegexRenameEngine.ResolveBatchTargets(
                sourceFiles.Select(f => f.RelativePath),
                request.RenameRules,
                request.PerFileContextFolders,
                maxPreviewItems: 1);
            if (!renameVal.IsValid)
            {
                return new OffloadPreFlightResult
                {
                    CanProceed = false,
                    SourceFileCount = sourceFiles.Count,
                    SourceTotalBytes = totalBytes,
                    ResolvedRelativeSubPath = relSub,
                    ErrorMessage = renameVal.ErrorMessage
                };
            }

            var destChecks = new List<OffloadDestinationCheck>();
            string firstBlockingError = string.Empty;
            var exactMatchedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var conflictSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sampleConflicts = new List<string>();

            foreach (var destRoot in cleanedDests)
            {
                string resolvedTarget = Path.GetFullPath(Path.Combine(destRoot, relSub));

                if (MasterSyncController.ArePathsOverlapping(sourceFull, resolvedTarget) ||
                    MasterSyncController.ArePathsOverlapping(sourceFull, destRoot))
                {
                    firstBlockingError = $"Destination '{destRoot}' overlaps with the source card.";
                }

                string? driveRoot = Path.GetPathRoot(destRoot);
                bool online = !string.IsNullOrEmpty(driveRoot) && Directory.Exists(driveRoot);
                long freeBytes = 0;
                if (online)
                {
                    try { freeBytes = new DriveInfo(driveRoot!).AvailableFreeSpace; }
                    catch { online = false; }
                }

                bool enoughSpace = online && freeBytes >= (totalBytes + SafetyFreeSpaceBufferBytes);
                bool exists = online && Directory.Exists(resolvedTarget) && Directory.EnumerateFileSystemEntries(resolvedTarget).Any();

                // Full duplicate & filename collision check inside the destination folder!
                int targetConflictsHere = 0;
                int targetExactHere = 0;
                if (exists)
                {
                    foreach (var sf in sourceFiles)
                    {
                        string mappedRel = preflightTargetMap.TryGetValue(sf.RelativePath, out var mr) ? mr : sf.RelativePath;
                        string candidateDest = Path.GetFullPath(Path.Combine(resolvedTarget, mappedRel));
                        if (!File.Exists(candidateDest)) continue;
                        try
                        {
                            var dfi = new FileInfo(candidateDest);
                            if (dfi.Length == sf.Size && Math.Abs((dfi.LastWriteTimeUtc - sf.LastWriteUtc).TotalSeconds) <= 2.1)
                            {
                                targetExactHere++;
                                exactMatchedSet.Add(mappedRel);
                            }
                            else
                            {
                                targetConflictsHere++;
                                if (conflictSet.Add(mappedRel) && sampleConflicts.Count < 5)
                                    sampleConflicts.Add(Path.GetFileName(mappedRel));
                            }
                        }
                        catch { }
                    }
                }

                string warn = string.Empty;
                if (!online)
                {
                    warn = "Destination drive is offline.";
                    if (string.IsNullOrEmpty(firstBlockingError)) firstBlockingError = $"Destination '{destRoot}' is offline.";
                }
                else if (!enoughSpace)
                {
                    warn = $"Insufficient space (need {TransferFileRecord.FormatBytes(totalBytes + SafetyFreeSpaceBufferBytes)}, only {TransferFileRecord.FormatBytes(freeBytes)} free).";
                    if (string.IsNullOrEmpty(firstBlockingError)) firstBlockingError = $"Insufficient free space on '{destRoot}'.";
                }
                else if (targetConflictsHere > 0)
                {
                    warn = $"⚠ {targetConflictsHere} conflicting file(s) with same name exist in destination — you will be prompted (never overwritten).";
                }
                else if (exists)
                {
                    warn = targetExactHere > 0
                        ? $"Folder exists ({targetExactHere} duplicate file(s) detected — you will be prompted)."
                        : "Folder exists — existing verified files will be checked.";
                }

                destChecks.Add(new OffloadDestinationCheck
                {
                    RootPath = destRoot,
                    ResolvedTargetFolder = resolvedTarget,
                    FreeBytes = freeBytes,
                    IsOnline = online,
                    HasEnoughSpace = enoughSpace,
                    TargetAlreadyExists = exists,
                    WarningText = warn
                });
            }

            return new OffloadPreFlightResult
            {
                CanProceed = string.IsNullOrEmpty(firstBlockingError),
                SourceFileCount = sourceFiles.Count,
                SourceTotalBytes = totalBytes,
                ResolvedRelativeSubPath = relSub,
                Destinations = destChecks,
                ExactMatchingFilesOnTarget = exactMatchedSet.Count,
                ConflictingFilesOnTarget = conflictSet.Count,
                SampleConflictNames = sampleConflicts,
                ErrorMessage = firstBlockingError
            };
        }

        public async Task<bool> ExecuteOffloadAsync(
            OffloadRequest request,
            IProgress<JobProgress>? progress = null,
            CancellationToken cancellationToken = default,
            AsyncPauseGate? pauseGate = null,
            TransferRecord? auditRecord = null)
        {
            var preflight = RunPreFlight(request);
            if (!preflight.CanProceed)
            {
                if (auditRecord != null)
                {
                    auditRecord.Status = "Failed";
                    auditRecord.CompletedUtc = DateTime.UtcNow;
                }
                throw new InvalidOperationException(preflight.ErrorMessage);
            }

            string sourceFull = Path.GetFullPath(request.SourcePath.Trim());
            var sourceFiles = FilterSelectedFiles(EnumerateSourceFiles(sourceFull), request.SelectedRelativePaths);
            var (targetPathBySource, batchVal) = RegexRenameEngine.ResolveBatchTargets(
                sourceFiles.Select(f => f.RelativePath),
                request.RenameRules,
                request.PerFileContextFolders,
                maxPreviewItems: 0);
            if (!batchVal.IsValid)
            {
                throw new InvalidOperationException(batchVal.ErrorMessage);
            }
            var targetFolders = preflight.Destinations.Select(d => d.ResolvedTargetFolder).ToList();

            if (auditRecord != null)
            {
                auditRecord.JobType = "Offload";
                auditRecord.StartedUtc = DateTime.UtcNow;
                auditRecord.VerificationMode = request.VerificationMode;
                auditRecord.Locations = new List<string> { sourceFull };
                auditRecord.Locations.AddRange(targetFolders);
            }

            foreach (var targetRoot in targetFolders)
            {
                Directory.CreateDirectory(targetRoot);
            }

            VerificationMode vMode = MasterSyncController.ParseVerificationMode(request.VerificationMode);
            int maxRetries = request.HashRetries > 0 ? request.HashRetries : 3;

            int totalFiles = sourceFiles.Count;
            long totalSourceBytes = sourceFiles.Sum(f => f.Size);
            int ioMultiplier = vMode == VerificationMode.None ? 1 : (request.DoubleVerifySource ? 3 : 2);
            long totalIoBytes = totalSourceBytes * ioMultiplier;

            int filesCompleted = 0;
            long completedSourceBytes = 0;
            long completedIoBytes = 0;
            long lastReportTick = 0;

            var activeStopwatch = new Stopwatch();
            void OnPauseStateChanged(bool paused)
            {
                if (paused) activeStopwatch.Stop();
                else activeStopwatch.Start();
            }

            if (pauseGate != null) pauseGate.PauseStateChanged += OnPauseStateChanged;
            if (pauseGate == null || !pauseGate.IsPaused) activeStopwatch.Start();

            void Report(long inFlightSource, long inFlightIo, string actionLabel, string fileName, bool force = false)
            {
                if (progress == null) return;
                long now = Environment.TickCount64;
                if (!force && now - lastReportTick < 50) return;
                lastReportTick = now;

                long curSrc = Math.Min(totalSourceBytes, completedSourceBytes + inFlightSource);
                long curIo = Math.Min(totalIoBytes, completedIoBytes + inFlightIo);
                double pct = totalIoBytes > 0 ? (double)curIo / totalIoBytes * 100.0 : 100.0;

                double sec = activeStopwatch.Elapsed.TotalSeconds;
                double speed = sec > 0.05 ? (curIo / 1048576.0) / sec : 0;
                TimeSpan? eta = speed > 0.1 && curIo < totalIoBytes
                    ? TimeSpan.FromSeconds(((totalIoBytes - curIo) / 1048576.0) / speed)
                    : null;

                progress.Report(new JobProgress
                {
                    TotalFiles = totalFiles,
                    FilesCompleted = filesCompleted,
                    TotalBytes = totalSourceBytes,
                    BytesCompleted = curSrc,
                    Percentage = Math.Clamp(pct, 0, 100),
                    SpeedMegabytesPerSecond = speed,
                    EstimatedRemaining = eta,
                    CurrentAction = actionLabel,
                    CurrentFileName = fileName
                });
            }

            var mhlByTarget = targetFolders.ToDictionary(t => t, _ => new List<MhlEntry>(), StringComparer.OrdinalIgnoreCase);
            var auditFiles = new List<TransferFileRecord>();

            try
            {
                foreach (var src in sourceFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(cancellationToken);

                    string fileName = Path.GetFileName(src.FullPath);
                    string targetRelPath = targetPathBySource.TryGetValue(src.RelativePath, out var mappedTarget)
                        ? mappedTarget
                        : RegexRenameEngine.ApplyToRelativePath(src.RelativePath, request.RenameRules);
                    string targetFileName = Path.GetFileName(targetRelPath);
                    var destFinalPaths = targetFolders
                        .Select(t => Path.GetFullPath(Path.Combine(t, targetRelPath)))
                        .ToList();

                    // Validate destination containment
                    for (int i = 0; i < targetFolders.Count; i++)
                    {
                        string rootNorm = EnsureTrailingSep(targetFolders[i]);
                        if (!destFinalPaths[i].StartsWith(rootNorm, StringComparison.OrdinalIgnoreCase))
                            throw new UnauthorizedAccessException($"Blocked path traversal outside offload target: {targetRelPath}");
                    }

                    // Optional skip if ALL targets already have an identical-size & timestamp file
                    if (request.SkipExistingVerified &&
                        destFinalPaths.All(p => File.Exists(p) &&
                                                new FileInfo(p).Length == src.Size &&
                                                Math.Abs((File.GetLastWriteTimeUtc(p) - src.LastWriteUtc).TotalSeconds) <= 2.1))
                    {
                        string existingHash = string.Empty;
                        string existingMhlFmt = "none";

                        if (vMode != VerificationMode.None)
                        {
                            Report(0, 0, "Verifying existing:", fileName, force: true);
                            var (sHex, sFmt) = await HashFileAsync(src.FullPath, vMode, cancellationToken, pauseGate);
                            var dHashes = await Task.WhenAll(destFinalPaths.Select(dp => HashFileAsync(dp, vMode, cancellationToken, pauseGate)));
                            if (dHashes.All(dh => string.Equals(dh.Hex, sHex, StringComparison.Ordinal)))
                            {
                                existingHash = sHex;
                                existingMhlFmt = sFmt;
                            }
                        }

                        if (vMode == VerificationMode.None || !string.IsNullOrEmpty(existingHash))
                        {
                            filesCompleted++;
                            completedSourceBytes += src.Size;
                            completedIoBytes += src.Size * ioMultiplier;
                            RecordVerifiedEntry(src, targetRelPath, destFinalPaths, targetFolders, existingHash, existingMhlFmt, vMode, mhlByTarget, auditFiles, auditRecord, wasSkippedExisting: true);
                            Report(0, 0, "Verified existing:", targetFileName, force: true);
                            continue;
                        }
                    }

                    // HARD ZERO-OVERWRITE GUARANTEE:
                    // If ANY target already has a file at destFinalPaths[i] (which was NOT verified identical above),
                    // NEVER overwrite it! Either suffix as Name_dup1.ext (KeepBothWithSuffix) or abort safely.
                    if (destFinalPaths.Any(File.Exists))
                    {
                        if (request.CollisionPolicy == OffloadCollisionPolicy.KeepBothWithSuffix)
                        {
                            string dirPart = Path.GetDirectoryName(targetRelPath) ?? string.Empty;
                            string stem = Path.GetFileNameWithoutExtension(targetRelPath);
                            string ext = Path.GetExtension(targetRelPath);
                            int dupIdx = 1;
                            while (true)
                            {
                                string candidateName = $"{stem}_dup{dupIdx}{ext}";
                                string candidateRel = string.IsNullOrEmpty(dirPart) ? candidateName : Path.Combine(dirPart, candidateName);
                                var candidateDests = targetFolders.Select(t => Path.GetFullPath(Path.Combine(t, candidateRel))).ToList();
                                if (!candidateDests.Any(File.Exists))
                                {
                                    targetRelPath = candidateRel;
                                    targetFileName = candidateName;
                                    destFinalPaths = candidateDests;
                                    break;
                                }
                                dupIdx++;
                            }
                        }
                        else
                        {
                            throw new InvalidOperationException(
                                $"Blocked clip overwrite: '{targetRelPath}' already exists in destination with different content. Choose a new Roll (+1) or Keep Both.");
                        }
                    }

                    TransferResult? finalResult = null;
                    for (int attempt = 1; attempt <= maxRetries; attempt++)
                    {
                        try
                        {
                            string retryTag = attempt > 1 ? $" [Retry {attempt}/{maxRetries}]" : string.Empty;
                            finalResult = await CopyOneToManyAndVerifyAsync(
                                src.FullPath,
                                destFinalPaths,
                                vMode,
                                request.DoubleVerifySource,
                                (stage, inFlightBytes, totalFileBytes) =>
                                {
                                    if (stage == TransferStage.Copying)
                                        Report(inFlightBytes, inFlightBytes, $"Offloading (1→{destFinalPaths.Count}){retryTag}:", targetFileName);
                                    else
                                        Report(totalFileBytes, totalFileBytes + inFlightBytes, $"Verifying ({destFinalPaths.Count}x){retryTag}:", targetFileName);
                                },
                                cancellationToken,
                                pauseGate);
                            break;
                        }
                        catch (IOException ex) when (ex.Message.Contains("HASH_MISMATCH", StringComparison.Ordinal))
                        {
                            if (auditRecord != null) auditRecord.TotalHashRetries++;
                            if (attempt == maxRetries) throw;
                        }
                    }

                    if (finalResult != null)
                    {
                        filesCompleted++;
                        completedSourceBytes += finalResult.BytesTransferred;
                        completedIoBytes += finalResult.BytesTransferred * ioMultiplier;
                        RecordVerifiedEntry(src, targetRelPath, destFinalPaths, targetFolders, finalResult.HashHex, finalResult.MhlHashFormat, vMode, mhlByTarget, auditFiles, auditRecord, wasSkippedExisting: false);
                        Report(0, 0, $"Verified (1→{destFinalPaths.Count}):", targetFileName, force: true);
                    }
                }

                // Generate ASC-MHL v2.0 receipt on every destination target & verify non-empty
                foreach (var kv in mhlByTarget)
                {
                    if (kv.Value.Count > 0)
                    {
                        string mhlPath = _mhlGenerator.GenerateReceipt(kv.Key, kv.Value, $"{request.CameraLabel}_{request.RollLabel}");
                        if (string.IsNullOrEmpty(mhlPath) || !File.Exists(mhlPath) || new FileInfo(mhlPath).Length == 0)
                        {
                            throw new IOException($"ASC-MHL v2.0 receipt generation failed or produced empty file at '{kv.Key}'.");
                        }
                        auditRecord?.MhlPaths.Add(mhlPath);
                    }
                }

                if (auditRecord != null)
                {
                    auditRecord.CompletedUtc = DateTime.UtcNow;
                    auditRecord.DurationSeconds = Math.Max(0.01, activeStopwatch.Elapsed.TotalSeconds);
                    auditRecord.TotalBytesTransferred = completedSourceBytes;
                    auditRecord.AverageSpeedMBps = auditRecord.DurationSeconds > 0.05 && completedSourceBytes > 0
                        ? (completedSourceBytes / 1048576.0) / auditRecord.DurationSeconds
                        : 0;
                    auditRecord.Status = "Completed";
                    auditRecord.Files = auditFiles;
                }

                return true;
            }
            finally
            {
                activeStopwatch.Stop();
                if (pauseGate != null) pauseGate.PauseStateChanged -= OnPauseStateChanged;
            }
        }

        private async Task<TransferResult> CopyOneToManyAndVerifyAsync(
            string sourcePath,
            IReadOnlyList<string> destinationPaths,
            VerificationMode mode,
            bool doubleVerifySource,
            Action<TransferStage, long, long> onProgress,
            CancellationToken ct,
            AsyncPauseGate? pauseGate)
        {
            var tempPaths = destinationPaths.Select(d => d + ".offload-temp").ToList();
            bool failed = false;

            try
            {
                foreach (var dest in destinationPaths)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                }

                using var sourceHasher = new StreamingHasher(mode);
                long totalBytes;
                byte[] buffer = new byte[BufferSize];

                var destStreams = new List<FileStream>(tempPaths.Count);
                try
                {
                    foreach (var tp in tempPaths)
                    {
                        destStreams.Add(new FileStream(tp, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous));
                    }

                    using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    totalBytes = sourceStream.Length;
                    long bytesCopied = 0;
                    int bytesRead;

                    // 1. READ ONCE -> HASH IN RAM -> WRITE TO ALL N TARGETS CONCURRENTLY!
                    while ((bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                    {
                        if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(ct);

                        var writeTasks = new Task[destStreams.Count];
                        for (int i = 0; i < destStreams.Count; i++)
                        {
                            writeTasks[i] = destStreams[i].WriteAsync(buffer.AsMemory(0, bytesRead), ct).AsTask();
                        }

                        if (mode != VerificationMode.None)
                        {
                            sourceHasher.Append(buffer.AsSpan(0, bytesRead));
                        }

                        await Task.WhenAll(writeTasks);
                        bytesCopied += bytesRead;
                        onProgress(TransferStage.Copying, bytesCopied, totalBytes);
                    }

                    await Task.WhenAll(destStreams.Select(s => s.FlushAsync(ct)));
                    await Task.WhenAll(destStreams.Select(s => Task.Run(() => s.Flush(flushToDisk: true), ct)));
                }
                finally
                {
                    foreach (var ds in destStreams)
                    {
                        try { await ds.DisposeAsync(); } catch { }
                    }
                }

                var (sourceHex, mhlFormat) = sourceHasher.FinalizeHash();

                // 2. PARALLEL READ-BACK VERIFICATION ACROSS ALL N DESTINATIONS
                if (mode != VerificationMode.None)
                {
                    long[] verifiedPerDest = new long[tempPaths.Count];

                    var verifyTasks = tempPaths.Select(async (tp, idx) =>
                    {
                        using var destHasher = new StreamingHasher(mode);
                        byte[] vBuf = new byte[BufferSize];
                        using var vs = new FileStream(tp, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        int r;
                        while ((r = await vs.ReadAsync(vBuf.AsMemory(0, vBuf.Length), ct)) > 0)
                        {
                            if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(ct);
                            destHasher.Append(vBuf.AsSpan(0, r));
                            Interlocked.Add(ref verifiedPerDest[idx], r);
                            long minVerified = verifiedPerDest.Min();
                            onProgress(TransferStage.Verifying, minVerified, totalBytes);
                        }
                        var (dHex, _) = destHasher.FinalizeHash();
                        return (DestIndex: idx, Hex: dHex);
                    }).ToList();

                    var results = await Task.WhenAll(verifyTasks);
                    foreach (var res in results)
                    {
                        if (!string.Equals(res.Hex, sourceHex, StringComparison.Ordinal))
                        {
                            throw new IOException($"HASH_MISMATCH: Destination #{res.DestIndex + 1} ({destinationPaths[res.DestIndex]}) failed {mode} verification.");
                        }
                    }

                    if (doubleVerifySource)
                    {
                        var (reReadHex, _) = await HashFileAsync(sourcePath, mode, ct, pauseGate);
                        if (!string.Equals(reReadHex, sourceHex, StringComparison.Ordinal))
                        {
                            throw new IOException("HASH_MISMATCH: Source camera card re-read digest differed from initial read!");
                        }
                    }
                }

                // 3. ATOMIC FINALIZE & TIMESTAMP PRESERVATION ON ALL N TARGETS
                DateTime srcWrite = File.GetLastWriteTimeUtc(sourcePath);
                DateTime srcCreate = File.GetCreationTimeUtc(sourcePath);

                for (int i = 0; i < tempPaths.Count; i++)
                {
                    string finalPath = destinationPaths[i];
                    File.Move(tempPaths[i], finalPath, overwrite: false);
                    File.SetLastWriteTimeUtc(finalPath, srcWrite);
                    File.SetCreationTimeUtc(finalPath, srcCreate);
                }

                return new TransferResult(sourceHex, mhlFormat, totalBytes);
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                if (failed)
                {
                    foreach (var tp in tempPaths)
                    {
                        try { if (File.Exists(tp)) File.Delete(tp); } catch { }
                    }
                }
            }
        }

        private static async Task<(string Hex, string MhlFormat)> HashFileAsync(
            string path,
            VerificationMode mode,
            CancellationToken ct,
            AsyncPauseGate? pauseGate)
        {
            using var hasher = new StreamingHasher(mode);
            byte[] buf = new byte[BufferSize];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int r;
            while ((r = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
            {
                if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(ct);
                hasher.Append(buf.AsSpan(0, r));
            }
            return hasher.FinalizeHash();
        }

        private static void RecordVerifiedEntry(
            SourceFileItem src,
            string targetRelPath,
            List<string> destFinalPaths,
            List<string> targetFolders,
            string hashHex,
            string mhlFormat,
            VerificationMode vMode,
            Dictionary<string, List<MhlEntry>> mhlByTarget,
            List<TransferFileRecord> auditFiles,
            TransferRecord? auditRecord,
            bool wasSkippedExisting)
        {
            if (vMode != VerificationMode.None && !string.IsNullOrEmpty(hashHex))
            {
                for (int i = 0; i < targetFolders.Count; i++)
                {
                    var fi = new FileInfo(destFinalPaths[i]);
                    mhlByTarget[targetFolders[i]].Add(new MhlEntry
                    {
                        RelativePath = targetRelPath,
                        Size = fi.Length,
                        HashAlgorithm = mhlFormat,
                        HashString = hashHex,
                        LastModifiedUtc = fi.LastWriteTimeUtc.ToString("O"),
                        CreationDateUtc = fi.CreationTimeUtc.ToString("O")
                    });
                }
            }

            if (auditRecord != null)
            {
                string origName = Path.GetFileName(src.FullPath);
                string finalName = Path.GetFileName(targetRelPath);
                auditRecord.FilesCopied++;
                auditFiles.Add(new TransferFileRecord
                {
                    FileName = finalName,
                    OriginalFileName = !string.Equals(origName, finalName, StringComparison.Ordinal) ? origName : null,
                    RelativePath = targetRelPath,
                    ActionKind = wasSkippedExisting ? "VerifiedExisting" : "Copied",
                    SizeBytes = src.Size,
                    SourcePath = src.FullPath,
                    DestinationPaths = destFinalPaths.ToList(),
                    HashAlgorithm = vMode == VerificationMode.None ? "None" : mhlFormat,
                    HashValue = hashHex,
                    Status = vMode == VerificationMode.None
                        ? "Copied (Unverified)"
                        : (wasSkippedExisting ? $"Verified Existing ({mhlFormat})" : $"Verified ({mhlFormat})"),
                    IsVideoClip = _videoClipExts.Contains(Path.GetExtension(src.FullPath))
                });
            }
        }

        private sealed record SourceFileItem(string FullPath, string RelativePath, long Size, DateTime LastWriteUtc);

        public static List<OffloadSelectableFile> ScanSelectableFiles(string sourceRoot)
        {
            if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
                return new List<OffloadSelectableFile>();

            return EnumerateSourceFiles(Path.GetFullPath(sourceRoot.Trim()))
                .Select(f => new OffloadSelectableFile
                {
                    FullPath = f.FullPath,
                    RelativePath = f.RelativePath,
                    FileName = Path.GetFileName(f.RelativePath),
                    SizeBytes = f.Size,
                    IsSelected = true
                })
                .ToList();
        }

        private static List<SourceFileItem> FilterSelectedFiles(List<SourceFileItem> allFiles, List<string>? selectedRelativePaths)
        {
            if (selectedRelativePaths == null || selectedRelativePaths.Count == 0)
                return allFiles;

            var allowed = new HashSet<string>(selectedRelativePaths, StringComparer.OrdinalIgnoreCase);
            return allFiles.Where(f => allowed.Contains(f.RelativePath)).ToList();
        }

        private static List<SourceFileItem> EnumerateSourceFiles(string sourceRoot)
        {
            var list = new List<SourceFileItem>();
            var stack = new Stack<string>();
            stack.Push(sourceRoot);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); }
                catch { continue; }

                foreach (var sd in subDirs)
                {
                    string name = Path.GetFileName(sd);
                    if (string.Equals(name, "ascmhl", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        if ((File.GetAttributes(sd) & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(sd);
                    }
                    catch { }
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir); }
                catch { continue; }

                foreach (var f in files)
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        string rel = Path.GetRelativePath(sourceRoot, f);
                        list.Add(new SourceFileItem(f, rel, fi.Length, fi.LastWriteTimeUtc));
                    }
                    catch { }
                }
            }

            return list.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string EnsureTrailingSep(string path) =>
            path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
    }
}
