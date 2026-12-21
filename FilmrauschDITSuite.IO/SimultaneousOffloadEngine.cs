using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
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
    /// Cinema-grade 1 -> N Simultaneous Camera Card Offload Engine (v1.2).
    /// Supports both "After each clip" and "At end of transfer" (with persisted inline source hashes
    /// and single-pass destination read-back), per-destination skip-existing, per-file Conflict Resolver
    /// decisions, configurable hidden/system file filtering, and ASC-MHL v2.0 sealing.
    /// </summary>
    public sealed class SimultaneousOffloadEngine
    {
        private const int BufferSize = 8 * 1024 * 1024;
        private const long SafetyFreeSpaceBufferBytes = 64L * 1024 * 1024; // 64 MB headroom
        private readonly AscMhlGenerator _mhlGenerator = new();
        private readonly StateManager _stateManager = new();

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
            var allSourceFiles = EnumerateSourceFiles(
                sourceFull,
                request.IgnoreHiddenFiles,
                request.HiddenIgnorePatterns,
                out int hiddenIgnoredCount,
                out List<string> sampleHiddenNames);
            var sourceFiles = FilterSelectedFiles(allSourceFiles, request.SelectedRelativePaths);
            long totalBytes = sourceFiles.Sum(f => f.Size);

            if (sourceFiles.Count == 0)
            {
                return new OffloadPreFlightResult
                {
                    CanProceed = false,
                    HiddenIgnoredCount = hiddenIgnoredCount,
                    SampleHiddenIgnoredNames = sampleHiddenNames,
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
                maxPreviewItems: 1,
                tokenContext: request);
            if (!renameVal.IsValid)
            {
                return new OffloadPreFlightResult
                {
                    CanProceed = false,
                    SourceFileCount = sourceFiles.Count,
                    SourceTotalBytes = totalBytes,
                    HiddenIgnoredCount = hiddenIgnoredCount,
                    SampleHiddenIgnoredNames = sampleHiddenNames,
                    ResolvedRelativeSubPath = relSub,
                    ErrorMessage = renameVal.ErrorMessage
                };
            }

            // Load earlier verified records for this project so previously verified clips count as present (Spec B2)
            var verifiedHistoryLookup = BuildVerifiedHistoryLookup(request.ProjectId);

            var destChecks = new List<OffloadDestinationCheck>();
            string firstBlockingError = string.Empty;
            var exactMatchedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var conflictSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sampleConflicts = new List<string>();
            var conflictsByRel = new Dictionary<string, OffloadConflictItem>(StringComparer.OrdinalIgnoreCase);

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

                bool exists = online && Directory.Exists(resolvedTarget) && Directory.EnumerateFileSystemEntries(resolvedTarget).Any();

                // Per-destination evaluation (Spec B2 / Board 02 / Board 05):
                int targetNewHere = 0;
                long targetNewBytesHere = 0;
                int targetConflictsHere = 0;
                int targetExactHere = 0;

                foreach (var sf in sourceFiles)
                {
                    string mappedRel = preflightTargetMap.TryGetValue(sf.RelativePath, out var mr) ? mr : sf.RelativePath;
                    string candidateDest = Path.GetFullPath(Path.Combine(resolvedTarget, mappedRel));

                    if (!online || !File.Exists(candidateDest))
                    {
                        targetNewHere++;
                        targetNewBytesHere += sf.Size;
                        continue;
                    }

                    try
                    {
                        var dfi = new FileInfo(candidateDest);
                        bool sameSize = dfi.Length == sf.Size;
                        bool sameMtime = Math.Abs((dfi.LastWriteTimeUtc - sf.LastWriteUtc).TotalSeconds) <= 2.1;
                        bool verifiedEarlier = sameSize && verifiedHistoryLookup.Contains(candidateDest);

                        if (sameSize && (sameMtime || verifiedEarlier))
                        {
                            targetExactHere++;
                            exactMatchedSet.Add(mappedRel);
                        }
                        else
                        {
                            targetConflictsHere++;
                            if (conflictSet.Add(mappedRel) && sampleConflicts.Count < 5)
                                sampleConflicts.Add(Path.GetFileName(mappedRel));

                            if (!conflictsByRel.TryGetValue(mappedRel, out var cItem))
                            {
                                cItem = new OffloadConflictItem
                                {
                                    SourceRelativePath = sf.RelativePath,
                                    TargetRelativePath = mappedRel,
                                    FileName = Path.GetFileName(mappedRel),
                                    SourceFullPath = sf.FullPath,
                                    SourceSizeBytes = sf.Size
                                };
                                conflictsByRel[mappedRel] = cItem;
                            }

                            string badge = dfi.Length < sf.Size
                                ? "smaller, incomplete?"
                                : (dfi.Length > sf.Size ? "larger, differs" : "same size, hash differs");

                            cItem.Destinations.Add(new OffloadConflictDestInfo
                            {
                                DestinationRoot = destRoot,
                                DestinationLabel = Path.GetPathRoot(destRoot)?.TrimEnd('\\') ?? destRoot,
                                DestinationFilePath = candidateDest,
                                Exists = true,
                                ExistingSizeBytes = dfi.Length,
                                StatusBadge = badge,
                                IsConflict = true
                            });
                        }
                    }
                    catch
                    {
                        targetNewHere++;
                        targetNewBytesHere += sf.Size;
                    }
                }

                bool enoughSpace = online && freeBytes >= (targetNewBytesHere + SafetyFreeSpaceBufferBytes);

                string warn = string.Empty;
                if (!online)
                {
                    warn = "Destination drive is offline.";
                    if (string.IsNullOrEmpty(firstBlockingError)) firstBlockingError = $"Destination '{destRoot}' is offline.";
                }
                else if (!enoughSpace)
                {
                    warn = $"Insufficient space (need {TransferFileRecord.FormatBytes(targetNewBytesHere + SafetyFreeSpaceBufferBytes)}, only {TransferFileRecord.FormatBytes(freeBytes)} free).";
                    if (string.IsNullOrEmpty(firstBlockingError)) firstBlockingError = $"Insufficient free space on '{destRoot}'.";
                }
                else if (targetConflictsHere > 0)
                {
                    warn = $"⚠ {targetConflictsHere} conflicting file(s) with same name exist in destination — resolve before starting (never overwritten silently).";
                }
                else if (exists)
                {
                    warn = targetExactHere > 0
                        ? $"{targetExactHere} identical clip(s) already backed up on this drive (will skip)."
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
                    NewFileCount = targetNewHere,
                    NewBytes = targetNewBytesHere,
                    AlreadyBackedUpCount = targetExactHere,
                    ConflictCount = targetConflictsHere,
                    WarningText = warn
                });
            }

            // Fill in "missing, will copy" / "identical, skipped" for non-conflicting destinations on each ConflictItem
            foreach (var cItem in conflictsByRel.Values)
            {
                foreach (var dc in destChecks)
                {
                    if (cItem.Destinations.Any(d => string.Equals(d.DestinationRoot, dc.RootPath, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    string candidateDest = Path.GetFullPath(Path.Combine(dc.ResolvedTargetFolder, cItem.TargetRelativePath));
                    bool existsHere = dc.IsOnline && File.Exists(candidateDest);
                    cItem.Destinations.Add(new OffloadConflictDestInfo
                    {
                        DestinationRoot = dc.RootPath,
                        DestinationLabel = dc.DriveShortLabel,
                        DestinationFilePath = candidateDest,
                        Exists = existsHere,
                        StatusBadge = existsHere ? "identical, skipped" : "missing, will copy",
                        IsIdentical = existsHere,
                        IsConflict = false
                    });
                }
            }

            long maxBytesToWrite = destChecks.Count > 0 ? destChecks.Max(d => d.NewBytes) : totalBytes;
            TimeSpan? estDuration = maxBytesToWrite > 0
                ? TimeSpan.FromSeconds(Math.Max(1.0, maxBytesToWrite / (450.0 * 1024 * 1024)))
                : TimeSpan.Zero;

            return new OffloadPreFlightResult
            {
                CanProceed = string.IsNullOrEmpty(firstBlockingError),
                SourceFileCount = sourceFiles.Count,
                SourceTotalBytes = totalBytes,
                HiddenIgnoredCount = hiddenIgnoredCount,
                SampleHiddenIgnoredNames = sampleHiddenNames,
                ResolvedRelativeSubPath = relSub,
                Destinations = destChecks,
                ExactMatchingFilesOnTarget = exactMatchedSet.Count,
                ConflictingFilesOnTarget = conflictSet.Count,
                SampleConflictNames = sampleConflicts,
                Conflicts = conflictsByRel.Values.ToList(),
                EstimatedDuration = estDuration,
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
            var sourceFiles = FilterSelectedFiles(
                EnumerateSourceFiles(sourceFull, request.IgnoreHiddenFiles, request.HiddenIgnorePatterns, out _, out _),
                request.SelectedRelativePaths);
            var (targetPathBySource, batchVal) = RegexRenameEngine.ResolveBatchTargets(
                sourceFiles.Select(f => f.RelativePath),
                request.RenameRules,
                request.PerFileContextFolders,
                maxPreviewItems: 0,
                tokenContext: request);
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
            bool endOfTransferMode = request.VerificationTiming == OffloadVerificationTiming.AtEndOfTransfer && vMode != VerificationMode.None;
            OffloadVerifyCheckpoint? verifyCheckpoint = endOfTransferMode
                ? new OffloadVerifyCheckpoint
                {
                    JobId = string.IsNullOrWhiteSpace(request.JobId) ? Guid.NewGuid().ToString("N") : request.JobId,
                    ProjectId = request.ProjectId,
                    SourcePath = sourceFull,
                    CameraLabel = request.CameraLabel,
                    RollLabel = request.RollLabel,
                    VerificationMode = request.VerificationMode,
                    TargetFolders = targetFolders.ToList(),
                    Status = "Copying"
                }
                : null;
            var verifiedHistoryLookup = BuildVerifiedHistoryLookup(request.ProjectId);

            try
            {
                foreach (var src in sourceFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(cancellationToken);

                    string fileName = Path.GetFileName(src.FullPath);
                    string targetRelPath = targetPathBySource.TryGetValue(src.RelativePath, out var mappedTarget)
                        ? mappedTarget
                        : RegexRenameEngine.ApplyToRelativePath(src.RelativePath, request.RenameRules, tokenContext: request);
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

                    // Per-destination skip-existing & conflict resolution (Spec B2 & Board 05)!
                    var activeDestIndices = new List<int>();
                    var skippedDestPaths = new List<string>();
                    string? cachedSourceHex = null;
                    string cachedMhlFmt = "none";

                    // Resolve user's explicit conflict decision if any (Board 05)
                    OffloadConflictAction explicitDecision = OffloadConflictAction.Unresolved;
                    if (request.PerFileConflictDecisions != null &&
                        request.PerFileConflictDecisions.TryGetValue(targetRelPath, out var dec))
                    {
                        explicitDecision = dec;
                    }

                    for (int i = 0; i < destFinalPaths.Count; i++)
                    {
                        string dp = destFinalPaths[i];
                        if (!File.Exists(dp))
                        {
                            activeDestIndices.Add(i);
                            continue;
                        }

                        var dfi = new FileInfo(dp);
                        bool sameSize = dfi.Length == src.Size;
                        bool verifiedEarlier = sameSize && verifiedHistoryLookup.Contains(dp);
                        bool isIdentical = false;

                        if (request.SkipExistingVerified && sameSize)
                        {
                            if (vMode == VerificationMode.None)
                            {
                                isIdentical = Math.Abs((dfi.LastWriteTimeUtc - src.LastWriteUtc).TotalSeconds) <= 2.1 || verifiedEarlier;
                            }
                            else
                            {
                                Report(0, 0, "Verifying existing:", fileName, force: true);
                                if (cachedSourceHex == null)
                                {
                                    (cachedSourceHex, cachedMhlFmt) = await HashFileAsync(src.FullPath, vMode, cancellationToken, pauseGate);
                                }
                                var (dHex, _) = await HashFileAsync(dp, vMode, cancellationToken, pauseGate);
                                isIdentical = string.Equals(dHex, cachedSourceHex, StringComparison.Ordinal);
                            }
                        }

                        if (isIdentical)
                        {
                            skippedDestPaths.Add(dp);
                            // Record existing verified file in MHL receipt for this target
                            if (!string.IsNullOrEmpty(cachedSourceHex) || vMode == VerificationMode.None)
                            {
                                string targetRoot = targetFolders[i];
                                string relForMhl = Path.GetRelativePath(targetRoot, dp);
                                var existingFi = new FileInfo(dp);
                                mhlByTarget[targetRoot].Add(new MhlEntry
                                {
                                    RelativePath = relForMhl,
                                    Size = existingFi.Length,
                                    HashAlgorithm = vMode == VerificationMode.None ? "none" : cachedMhlFmt,
                                    HashString = cachedSourceHex ?? string.Empty,
                                    LastModifiedUtc = existingFi.LastWriteTimeUtc.ToString("O"),
                                    CreationDateUtc = existingFi.CreationTimeUtc.ToString("O")
                                });
                            }
                            continue;
                        }

                        // Conflict on destination i (file exists and is NOT identical!)
                        if (explicitDecision == OffloadConflictAction.Skip)
                        {
                            auditFiles.Add(new TransferFileRecord
                            {
                                FileName = targetFileName,
                                RelativePath = targetRelPath,
                                ActionKind = "ConflictSkipped",
                                SizeBytes = src.Size,
                                SourcePath = src.FullPath,
                                DestinationPaths = new List<string> { dp },
                                Status = "Skipped (Conflict)",
                                ErrorDetail = $"Skipped on {Path.GetPathRoot(dp)} by user in Conflict Resolver",
                                IsVideoClip = _videoClipExts.Contains(Path.GetExtension(src.FullPath))
                            });
                            continue;
                        }
                        else if (explicitDecision == OffloadConflictAction.Overwrite)
                        {
                            activeDestIndices.Add(i);
                            continue;
                        }
                        else if (explicitDecision == OffloadConflictAction.KeepBothRenameExisting)
                        {
                            // Board 05: rename the EXISTING file on destination i with a suffix so the incoming clip keeps its canonical name!
                            string renamedExisting = FindUniqueSuffixPath(dp, "_prev");
                            File.Move(dp, renamedExisting);
                            activeDestIndices.Add(i);
                            continue;
                        }
                        else if (request.CollisionPolicy == OffloadCollisionPolicy.KeepBothWithSuffix)
                        {
                            // Legacy KeepBothWithSuffix: suffix the incoming clip as _dup1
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
                                    activeDestIndices.Clear();
                                    for (int k = 0; k < destFinalPaths.Count; k++) activeDestIndices.Add(k);
                                    break;
                                }
                                dupIdx++;
                            }
                            break;
                        }
                        else
                        {
                            throw new InvalidOperationException(
                                $"Blocked clip overwrite: '{targetRelPath}' already exists in destination with different content. Resolve conflicts or choose a new Roll (+1).");
                        }
                    }

                    // Log skipped identical destinations in the report with their reason (Spec B2)
                    if (skippedDestPaths.Count > 0)
                    {
                        auditFiles.Add(new TransferFileRecord
                        {
                            FileName = targetFileName,
                            OriginalFileName = !string.Equals(fileName, targetFileName, StringComparison.Ordinal) ? fileName : null,
                            RelativePath = targetRelPath,
                            ActionKind = "VerifiedExisting",
                            SizeBytes = src.Size,
                            SourcePath = src.FullPath,
                            DestinationPaths = skippedDestPaths,
                            HashAlgorithm = vMode == VerificationMode.None ? "None" : cachedMhlFmt,
                            HashValue = cachedSourceHex ?? string.Empty,
                            Status = $"Skipped (already verified on {skippedDestPaths.Count} target(s))",
                            ErrorDetail = "Identical file already verified on destination",
                            IsVideoClip = _videoClipExts.Contains(Path.GetExtension(src.FullPath))
                        });
                    }

                    // If ALL destinations already had an identical copy (or were skipped), move on!
                    if (activeDestIndices.Count == 0)
                    {
                        filesCompleted++;
                        completedSourceBytes += src.Size;
                        completedIoBytes += src.Size * ioMultiplier;
                        Report(0, 0, "Verified existing:", targetFileName, force: true);
                        continue;
                    }

                    var activeDestPaths = activeDestIndices.Select(idx => destFinalPaths[idx]).ToList();
                    var activeTargetFolders = activeDestIndices.Select(idx => targetFolders[idx]).ToList();

                    if (endOfTransferMode)
                    {
                        // Spec B1 ("At end of transfer"): Copy 1->N with inline source hashing, persist source hash to disk!
                        var copyRes = await CopyOneToManyInlineHashOnlyAsync(
                            src.FullPath,
                            activeDestPaths,
                            vMode,
                            (inFlightBytes, _) => Report(inFlightBytes, inFlightBytes, $"Copying (1→{activeDestPaths.Count}, hashing source):", targetFileName),
                            cancellationToken,
                            pauseGate,
                            request.PartialFilePolicy);

                        verifyCheckpoint!.Files.Add(new OffloadVerifyCheckpointFile
                        {
                            SourceRelativePath = src.RelativePath,
                            TargetRelativePath = targetRelPath,
                            SourceFullPath = src.FullPath,
                            SizeBytes = copyRes.BytesTransferred,
                            SourceLastWriteUtc = src.LastWriteUtc,
                            SourceHashHex = copyRes.HashHex,
                            MhlHashFormat = copyRes.MhlHashFormat,
                            DestinationPaths = activeDestPaths
                        });
                        _stateManager.SaveOffloadVerifyCheckpoint(verifyCheckpoint);

                        filesCompleted++;
                        completedSourceBytes += copyRes.BytesTransferred;
                        completedIoBytes += copyRes.BytesTransferred;
                        Report(0, 0, "Copied (queued for end verify):", targetFileName, force: true);
                    }
                    else
                    {
                        // Spec B1 ("After each clip"): Copy 1->N + immediate read-back verify per clip
                        TransferResult? finalResult = null;
                        for (int attempt = 1; attempt <= maxRetries; attempt++)
                        {
                            try
                            {
                                string retryTag = attempt > 1 ? $" [Retry {attempt}/{maxRetries}]" : string.Empty;
                                finalResult = await CopyOneToManyAndVerifyAsync(
                                    src.FullPath,
                                    activeDestPaths,
                                    vMode,
                                    request.DoubleVerifySource,
                                    (stage, inFlightBytes, totalFileBytes) =>
                                    {
                                        if (stage == TransferStage.Copying)
                                            Report(inFlightBytes, inFlightBytes, $"Offloading (1→{activeDestPaths.Count}){retryTag}:", targetFileName);
                                        else
                                            Report(totalFileBytes, totalFileBytes + inFlightBytes, $"Verifying ({activeDestPaths.Count}x){retryTag}:", targetFileName);
                                    },
                                    cancellationToken,
                                    pauseGate,
                                    request.PartialFilePolicy);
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
                            RecordVerifiedEntry(src, targetRelPath, activeDestPaths, activeTargetFolders, finalResult.HashHex, finalResult.MhlHashFormat, vMode, mhlByTarget, auditFiles, auditRecord, wasSkippedExisting: false);
                            Report(0, 0, $"Verified (1→{activeDestPaths.Count}):", targetFileName, force: true);
                        }
                    }
                }

                // Spec B1 Phase 2 ("At end of transfer"): Job status stays "Copied, not verified" until every destination is read once & matched!
                if (endOfTransferMode && verifyCheckpoint != null && verifyCheckpoint.Files.Count > 0)
                {
                    verifyCheckpoint.Status = "CopiedNotVerified";
                    _stateManager.SaveOffloadVerifyCheckpoint(verifyCheckpoint);
                    if (auditRecord != null) auditRecord.Status = "Copied, not verified";

                    // Allow test/caller hooks or crash recovery to observe "Copied, not verified" state before verify runs
                    Report(0, 0, "Copied, not verified", "Starting destination verification...", force: true);

                    var perDestBytesTotal = new long[targetFolders.Count];
                    var perDestBytesVerified = new long[targetFolders.Count];
                    for (int dIdx = 0; dIdx < targetFolders.Count; dIdx++)
                    {
                        string tRoot = EnsureTrailingSep(targetFolders[dIdx]);
                        perDestBytesTotal[dIdx] = verifyCheckpoint.Files
                            .Where(f => f.DestinationPaths.Any(p => p.StartsWith(tRoot, StringComparison.OrdinalIgnoreCase)))
                            .Sum(f => f.SizeBytes);
                    }

                    string BuildVerifySummary()
                    {
                        var parts = new List<string>();
                        for (int dIdx = 0; dIdx < targetFolders.Count; dIdx++)
                        {
                            if (perDestBytesTotal[dIdx] <= 0) continue;
                            int pct = (int)Math.Clamp(perDestBytesVerified[dIdx] * 100.0 / perDestBytesTotal[dIdx], 0, 100);
                            string drv = Path.GetPathRoot(targetFolders[dIdx])?.TrimEnd('\\') ?? $"T{dIdx + 1}";
                            parts.Add($"{drv} {pct}%");
                        }
                        return parts.Count > 0 ? $"Copied, not verified — verify {string.Join(" • ", parts)}" : "Copied, not verified";
                    }

                    // Read each destination drive sequentially ONCE in parallel across drives (gentle on HDDs!)
                    var verifyDestTasks = targetFolders.Select(async (tFolder, dIdx) =>
                    {
                        string tRootNorm = EnsureTrailingSep(tFolder);
                        foreach (var cpFile in verifyCheckpoint.Files)
                        {
                            string? destPath = cpFile.DestinationPaths.FirstOrDefault(p => p.StartsWith(tRootNorm, StringComparison.OrdinalIgnoreCase));
                            if (destPath == null) continue;

                            cancellationToken.ThrowIfCancellationRequested();
                            if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(cancellationToken);

                            var (dHex, _) = await HashFileAsync(destPath, vMode, cancellationToken, pauseGate, bytesReadChunk =>
                            {
                                Interlocked.Add(ref perDestBytesVerified[dIdx], bytesReadChunk);
                                long minVerifiedAcrossDests = perDestBytesVerified.Sum() / Math.Max(1, targetFolders.Count);
                                Report(0, minVerifiedAcrossDests, BuildVerifySummary(), Path.GetFileName(destPath));
                            });

                            if (!string.Equals(dHex, cpFile.SourceHashHex, StringComparison.Ordinal))
                            {
                                throw new IOException($"HASH_MISMATCH during end-of-transfer verification on '{destPath}': expected {cpFile.SourceHashHex}, got {dHex}.");
                            }

                            lock (cpFile.VerifiedDestinationPaths)
                            {
                                if (!cpFile.VerifiedDestinationPaths.Contains(destPath, StringComparer.OrdinalIgnoreCase))
                                    cpFile.VerifiedDestinationPaths.Add(destPath);
                            }
                        }
                    }).ToList();

                    await Task.WhenAll(verifyDestTasks);

                    // Record all verified entries into MHL & audit log now that every destination matched!
                    foreach (var cpFile in verifyCheckpoint.Files)
                    {
                        var srcStub = new SourceFileItem(cpFile.SourceFullPath, cpFile.SourceRelativePath, cpFile.SizeBytes, cpFile.SourceLastWriteUtc);
                        var matchedFolders = cpFile.DestinationPaths
                            .Select(dp => targetFolders.First(tf => dp.StartsWith(EnsureTrailingSep(tf), StringComparison.OrdinalIgnoreCase)))
                            .ToList();
                        RecordVerifiedEntry(srcStub, cpFile.TargetRelativePath, cpFile.DestinationPaths, matchedFolders, cpFile.SourceHashHex, cpFile.MhlHashFormat, vMode, mhlByTarget, auditFiles, auditRecord, wasSkippedExisting: false);
                    }

                    verifyCheckpoint.Status = "Verified";
                    _stateManager.DeleteOffloadVerifyCheckpoint(verifyCheckpoint.JobId);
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
            AsyncPauseGate? pauseGate,
            PartialFileCleanupPolicy partialFilePolicy = PartialFileCleanupPolicy.RemoveAndList)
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
                    File.Move(tempPaths[i], finalPath, overwrite: true);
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
                    CleanupOrFlagPartialTempFiles(tempPaths, partialFilePolicy);
                }
            }
        }

        /// <summary>
        /// Spec B1 ("At end of transfer" Phase 1): Reads source once, hashes inline in RAM, writes
        /// concurrently to all active destinations, flushes to disk, and moves to final path.
        /// Read-back verification runs in Phase 2 after all clips finish copying.
        /// </summary>
        private async Task<TransferResult> CopyOneToManyInlineHashOnlyAsync(
            string sourcePath,
            IReadOnlyList<string> destinationPaths,
            VerificationMode mode,
            Action<long, long> onProgress,
            CancellationToken ct,
            AsyncPauseGate? pauseGate,
            PartialFileCleanupPolicy partialFilePolicy = PartialFileCleanupPolicy.RemoveAndList)
        {
            var tempPaths = destinationPaths.Select(d => d + ".offload-temp").ToList();
            bool failed = false;

            try
            {
                foreach (var dest in destinationPaths)
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

                using var sourceHasher = new StreamingHasher(mode);
                long totalBytes;
                byte[] buffer = new byte[BufferSize];

                var destStreams = new List<FileStream>(tempPaths.Count);
                try
                {
                    foreach (var tp in tempPaths)
                        destStreams.Add(new FileStream(tp, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous));

                    using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    totalBytes = sourceStream.Length;
                    long bytesCopied = 0;
                    int bytesRead;

                    while ((bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                    {
                        if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(ct);

                        var writeTasks = new Task[destStreams.Count];
                        for (int i = 0; i < destStreams.Count; i++)
                            writeTasks[i] = destStreams[i].WriteAsync(buffer.AsMemory(0, bytesRead), ct).AsTask();

                        if (mode != VerificationMode.None)
                            sourceHasher.Append(buffer.AsSpan(0, bytesRead));

                        await Task.WhenAll(writeTasks);
                        bytesCopied += bytesRead;
                        onProgress(bytesCopied, totalBytes);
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
                DateTime srcWrite = File.GetLastWriteTimeUtc(sourcePath);
                DateTime srcCreate = File.GetCreationTimeUtc(sourcePath);

                for (int i = 0; i < tempPaths.Count; i++)
                {
                    string finalPath = destinationPaths[i];
                    File.Move(tempPaths[i], finalPath, overwrite: true);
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
                    CleanupOrFlagPartialTempFiles(tempPaths, partialFilePolicy);
                }
            }
        }

        /// <summary>
        /// Track A1: Never leave an unmarked partial file on cancel/failure.
        /// RemoveAndList deletes temp files cleanly; KeepFlaggedIncomplete renames them to *.incomplete.
        /// </summary>
        public static void CleanupOrFlagPartialTempFiles(IReadOnlyList<string> tempPaths, PartialFileCleanupPolicy policy)
        {
            foreach (var tp in tempPaths)
            {
                try
                {
                    if (!File.Exists(tp)) continue;
                    if (policy == PartialFileCleanupPolicy.KeepFlaggedIncomplete)
                    {
                        string basePath = tp.EndsWith(".offload-temp", StringComparison.OrdinalIgnoreCase)
                            ? tp[..^".offload-temp".Length]
                            : tp;
                        string flagged = basePath + ".incomplete";
                        File.Move(tp, flagged, overwrite: true);
                    }
                    else
                    {
                        File.Delete(tp);
                    }
                }
                catch { }
            }
        }

        private static async Task<(string Hex, string MhlFormat)> HashFileAsync(
            string path,
            VerificationMode mode,
            CancellationToken ct,
            AsyncPauseGate? pauseGate,
            Action<long>? onChunkRead = null)
        {
            using var hasher = new StreamingHasher(mode);
            byte[] buf = new byte[BufferSize];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int r;
            while ((r = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
            {
                if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(ct);
                hasher.Append(buf.AsSpan(0, r));
                onChunkRead?.Invoke(r);
            }
            return hasher.FinalizeHash();
        }

        private HashSet<string> BuildVerifiedHistoryLookup(string? projectId)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var records = _stateManager.LoadTransferRecords(string.IsNullOrWhiteSpace(projectId) ? null : projectId);
                foreach (var rec in records)
                {
                    if (!string.Equals(rec.Status, "Completed", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var f in rec.Files)
                    {
                        if (string.IsNullOrWhiteSpace(f.HashValue)) continue;
                        foreach (var dp in f.DestinationPaths)
                        {
                            if (!string.IsNullOrWhiteSpace(dp)) set.Add(dp);
                        }
                    }
                }
            }
            catch { }
            return set;
        }

        private static string FindUniqueSuffixPath(string existingPath, string suffixBase)
        {
            string dir = Path.GetDirectoryName(existingPath) ?? string.Empty;
            string stem = Path.GetFileNameWithoutExtension(existingPath);
            string ext = Path.GetExtension(existingPath);
            int idx = 1;
            while (true)
            {
                string candidate = Path.Combine(dir, $"{stem}{suffixBase}{idx}{ext}");
                if (!File.Exists(candidate)) return candidate;
                idx++;
            }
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

        public static List<OffloadSelectableFile> ScanSelectableFiles(
            string sourceRoot,
            bool ignoreHiddenFiles = true,
            List<string>? hiddenIgnorePatterns = null)
        {
            if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
                return new List<OffloadSelectableFile>();

            return EnumerateSourceFiles(
                    Path.GetFullPath(sourceRoot.Trim()),
                    ignoreHiddenFiles,
                    hiddenIgnorePatterns ?? OffloadHiddenFileDefaults.CreateDefaultList(),
                    out _,
                    out _)
                .Select(f => new OffloadSelectableFile
                {
                    FullPath = f.FullPath,
                    RelativePath = f.RelativePath,
                    FileName = Path.GetFileName(f.RelativePath),
                    SizeBytes = f.Size,
                    LastWriteUtcTicks = f.LastWriteUtc.Ticks,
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

        private static bool IsHiddenOrIgnoredName(string name, FileAttributes attrs, bool ignoreHiddenFiles, List<string>? patterns)
        {
            if (string.Equals(name, "ascmhl", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!ignoreHiddenFiles) return false;

            if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                return true;

            if (name.StartsWith(".", StringComparison.Ordinal))
                return true;

            if (patterns != null)
            {
                foreach (var p in patterns)
                {
                    if (!string.IsNullOrWhiteSpace(p) &&
                        FileSystemName.MatchesSimpleExpression(p.Trim(), name, ignoreCase: true))
                        return true;
                }
            }

            return false;
        }

        private static List<SourceFileItem> EnumerateSourceFiles(
            string sourceRoot,
            bool ignoreHiddenFiles,
            List<string>? hiddenIgnorePatterns,
            out int hiddenIgnoredCount,
            out List<string> sampleHiddenNames)
        {
            var list = new List<SourceFileItem>();
            hiddenIgnoredCount = 0;
            sampleHiddenNames = new List<string>();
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
                    try
                    {
                        var attrs = File.GetAttributes(sd);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                        if (IsHiddenOrIgnoredName(name, attrs, ignoreHiddenFiles, hiddenIgnorePatterns))
                        {
                            hiddenIgnoredCount++;
                            if (sampleHiddenNames.Count < 6 && !sampleHiddenNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                                sampleHiddenNames.Add(name);
                            continue;
                        }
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
                        if (IsHiddenOrIgnoredName(fi.Name, fi.Attributes, ignoreHiddenFiles, hiddenIgnorePatterns))
                        {
                            hiddenIgnoredCount++;
                            if (sampleHiddenNames.Count < 6 && !sampleHiddenNames.Contains(fi.Name, StringComparer.OrdinalIgnoreCase))
                                sampleHiddenNames.Add(fi.Name);
                            continue;
                        }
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
