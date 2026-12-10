using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.MHL;

namespace FilmrauschDITSuite.IO
{
    /// <summary>
    /// N-Way Smart Mirror Delta Sync Engine.
    /// Compares 2..N peer folders against each other and against each peer's last saved baseline snapshot:
    ///   1. New files on any peer are copied to all other online peers.
    ///   2. Modified files (different size or >2s newer timestamp) keep ONLY the newest updated file and overwrite older copies.
    ///   3. Files that existed in a peer's baseline snapshot and were deleted are truly deleted on other peers
    ///      (unless another peer updated that file since the baseline, or renamed/moved it locally).
    ///   4. Local renames (>=64 KB matching size &amp; timestamp) execute instant local File.Move instead of delete+re-copy.
    /// </summary>
    public class MultiFolderSyncEngine
    {
        // 2.1s tolerance prevents false re-copies across NTFS (100ns) <-> exFAT (10ms) <-> FAT32/GoogleDrive (2s)
        private const double TimestampToleranceSeconds = 2.1;
        private const long MinRenameOptimizationSize = 64 * 1024;

        private readonly DifferentialScanner _scanner = new();
        private readonly TransferEngine _transferEngine = new();
        private readonly AscMhlGenerator _mhlGenerator = new();
        private readonly StateManager _stateManager = new();

        public MultiSyncPlan BuildSyncPlan(SyncProfile profile, ScannerOptions? customOptions = null)
        {
            profile.EnsurePeersMigrated();

            var distinctPeers = profile.PeerFolders
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var onlinePeers = distinctPeers.Where(Directory.Exists).ToList();
            var offlinePeers = distinctPeers.Where(p => !Directory.Exists(p)).ToList();

            if (onlinePeers.Count < 2)
            {
                return new MultiSyncPlan
                {
                    ProfileId = profile.SyncID,
                    ProfileName = profile.Name,
                    OnlinePeers = onlinePeers,
                    OfflinePeers = offlinePeers,
                    ErrorMessage = $"At least 2 online folders are required to sync ({onlinePeers.Count} of {distinctPeers.Count} currently online)."
                };
            }

            // Ensure no two peer folders are nested inside one another
            for (int i = 0; i < onlinePeers.Count; i++)
            {
                for (int j = i + 1; j < onlinePeers.Count; j++)
                {
                    if (MasterSyncController.ArePathsOverlapping(onlinePeers[i], onlinePeers[j]))
                    {
                        return new MultiSyncPlan
                        {
                            ProfileId = profile.SyncID,
                            ProfileName = profile.Name,
                            OnlinePeers = onlinePeers,
                            OfflinePeers = offlinePeers,
                            ErrorMessage = $"Folders '{onlinePeers[i]}' and '{onlinePeers[j]}' overlap (one is inside the other)."
                        };
                    }
                }
            }

            var appSettings = _stateManager.LoadSettings();
            DitProject? ownerProject = !profile.IsGlobal
                ? _stateManager.LoadProjects().FirstOrDefault(p => string.Equals(p.ProjectId, profile.ProjectId, StringComparison.OrdinalIgnoreCase))
                : null;

            var options = customOptions ?? new ScannerOptions
            {
                HeavyExtensions = ScannerOptions.ParseCsvList(appSettings.HeavyExts),
                IgnorePatterns = ScannerOptions.ResolveEffectiveIgnores(appSettings, ownerProject, profile),
                ProxyMode = string.IsNullOrWhiteSpace(profile.ProxyMode) ? "Standard (Sync Everything)" : profile.ProxyMode
            };

            var liveStates = new Dictionary<string, Dictionary<string, FileState>>(StringComparer.OrdinalIgnoreCase);
            var baselines = new Dictionary<string, Dictionary<string, FileStateEntity>>(StringComparer.OrdinalIgnoreCase);

            // Map each peer to a stable baseline ID (using VolumeSerial + relative path if available so drive-letter changes keep their baseline!)
            foreach (var peer in onlinePeers)
            {
                liveStates[peer] = _scanner.ScanDirectory(peer, options);
                baselines[peer] = _stateManager.LoadFolderState(BuildPeerBaselineId(profile, peer));
            }

            // Detect local file renames per peer: (vanished baseline path) -> (newly added path with identical Size & Timestamp)
            var detectedMoves = DetectLocalMoves(onlinePeers, liveStates, baselines);
            var moveTargetsHandled = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // "{peer}|{newRelPath}"

            var actions = new List<MultiSyncActionItem>();

            // Gather all unique file relative paths across live scans and baselines
            var allFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var peer in onlinePeers)
            {
                foreach (var kv in liveStates[peer])
                {
                    if (!kv.Value.IsDirectory) allFilePaths.Add(kv.Key);
                }
                foreach (var kv in baselines[peer])
                {
                    if (kv.Value.Type == "File") allFilePaths.Add(kv.Key);
                }
            }

            // Phase A: Plan local moves first so moved files don't get deleted + re-copied
            foreach (var mv in detectedMoves)
            {
                foreach (var targetPeer in onlinePeers)
                {
                    if (string.Equals(targetPeer, mv.OriginPeer, StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool hasOld = liveStates[targetPeer].TryGetValue(mv.OldRelPath, out var targetOldFile) && !targetOldFile.IsDirectory;
                    bool hasNew = liveStates[targetPeer].ContainsKey(mv.NewRelPath);

                    if (hasOld && !hasNew && SameFileSignature(targetOldFile!, mv.MovedFile))
                    {
                        actions.Add(new MultiSyncActionItem
                        {
                            Kind = MultiSyncActionKind.MoveLocal,
                            OldRelativePath = mv.OldRelPath,
                            RelativePath = mv.NewRelPath,
                            SourcePeerPath = mv.OriginPeer,
                            TargetPeerPath = targetPeer,
                            FileSize = mv.MovedFile.Size,
                            Reason = $"Renamed locally on {ShortFolderName(mv.OriginPeer)}"
                        });
                        moveTargetsHandled.Add($"{targetPeer}|{mv.OldRelPath}");
                        moveTargetsHandled.Add($"{targetPeer}|{mv.NewRelPath}");
                    }
                }
            }

            // Phase B: Evaluate every file path across all online peers
            foreach (var relPath in allFilePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var presentOn = onlinePeers
                    .Where(p => liveStates[p].TryGetValue(relPath, out var fs) && !fs.IsDirectory)
                    .ToList();

                var deletedOn = onlinePeers
                    .Where(p => !liveStates[p].ContainsKey(relPath) &&
                                baselines[p].TryGetValue(relPath, out var bf) &&
                                bf.Type == "File")
                    .ToList();

                if (presentOn.Count == 0)
                {
                    continue; // Already absent everywhere
                }

                if (deletedOn.Count > 0)
                {
                    // Check if ANY surviving peer modified this file AFTER its baseline snapshot
                    var modifiedSurvivors = presentOn
                        .Where(p =>
                        {
                            if (!baselines[p].TryGetValue(relPath, out var baseEntry) || baseEntry.Type != "File")
                                return true; // Brand-new on this peer since its last sync
                            return !SameBaselineSignature(liveStates[p][relPath], baseEntry);
                        })
                        .ToList();

                    if (modifiedSurvivors.Count == 0)
                    {
                        // Confirmed intentional deletion! Delete from all remaining online peers (unless already handled by MoveLocal)
                        string deleterName = ShortFolderName(deletedOn[0]);
                        foreach (var targetPeer in presentOn)
                        {
                            if (moveTargetsHandled.Contains($"{targetPeer}|{relPath}"))
                                continue;

                            actions.Add(new MultiSyncActionItem
                            {
                                Kind = MultiSyncActionKind.DeleteFile,
                                RelativePath = relPath,
                                TargetPeerPath = targetPeer,
                                FileSize = liveStates[targetPeer][relPath].Size,
                                Reason = $"Deleted on {deleterName} since last sync"
                            });
                        }
                        continue;
                    }

                    // Otherwise, a peer updated this file more recently than the baseline -> keep the newest updated file!
                    presentOn = modifiedSurvivors;
                }

                // Pick the single Winning Peer with the newest LastModifiedUtc
                string winnerPeer = presentOn
                    .OrderByDescending(p => ParseUtc(liveStates[p][relPath].LastModifiedUtc))
                    .ThenByDescending(p => liveStates[p][relPath].Size)
                    .First();

                var winnerState = liveStates[winnerPeer][relPath];
                string winnerLabel = ShortFolderName(winnerPeer);

                foreach (var targetPeer in onlinePeers)
                {
                    if (string.Equals(targetPeer, winnerPeer, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (moveTargetsHandled.Contains($"{targetPeer}|{relPath}"))
                        continue;

                    bool existsOnTarget = liveStates[targetPeer].TryGetValue(relPath, out var targetState) && !targetState.IsDirectory;

                    if (!existsOnTarget)
                    {
                        actions.Add(new MultiSyncActionItem
                        {
                            Kind = MultiSyncActionKind.CopyNew,
                            RelativePath = relPath,
                            SourcePeerPath = winnerPeer,
                            TargetPeerPath = targetPeer,
                            FileSize = winnerState.Size,
                            Reason = $"New file from {winnerLabel}"
                        });
                    }
                    else if (!SameFileSignature(winnerState, targetState!))
                    {
                        actions.Add(new MultiSyncActionItem
                        {
                            Kind = MultiSyncActionKind.UpdateExisting,
                            RelativePath = relPath,
                            SourcePeerPath = winnerPeer,
                            TargetPeerPath = targetPeer,
                            FileSize = winnerState.Size,
                            Reason = $"Updated file ({winnerLabel} has newer version)"
                        });
                    }
                }
            }

            // Phase C: Evaluate explicit directory creations & directory deletions
            var allDirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var peer in onlinePeers)
            {
                foreach (var kv in liveStates[peer])
                {
                    if (kv.Value.IsDirectory) allDirPaths.Add(kv.Key);
                }
                foreach (var kv in baselines[peer])
                {
                    if (kv.Value.Type == "Dir") allDirPaths.Add(kv.Key);
                }
            }

            foreach (var dirRel in allDirPaths.OrderBy(d => d.Length))
            {
                var dirPresentOn = onlinePeers.Where(p => liveStates[p].TryGetValue(dirRel, out var ds) && ds.IsDirectory).ToList();
                var dirDeletedOn = onlinePeers.Where(p => !liveStates[p].ContainsKey(dirRel) && baselines[p].TryGetValue(dirRel, out var bd) && bd.Type == "Dir").ToList();

                if (dirPresentOn.Count == 0) continue;

                // Does any planned copy/move write into this directory?
                string dirPrefix = dirRel + Path.DirectorySeparatorChar;
                bool neededByIncomingFiles = actions.Any(a =>
                    a.Kind is MultiSyncActionKind.CopyNew or MultiSyncActionKind.UpdateExisting or MultiSyncActionKind.MoveLocal &&
                    a.RelativePath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase));

                if (dirDeletedOn.Count > 0 && !neededByIncomingFiles)
                {
                    foreach (var targetPeer in dirPresentOn)
                    {
                        // Only delete directory if no newly-created non-baseline files remain inside it on targetPeer
                        bool hasModifiedChild = liveStates[targetPeer].Any(kv =>
                            !kv.Value.IsDirectory &&
                            kv.Key.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase) &&
                            actions.All(a => !(a.Kind == MultiSyncActionKind.DeleteFile &&
                                               string.Equals(a.TargetPeerPath, targetPeer, StringComparison.OrdinalIgnoreCase) &&
                                               string.Equals(a.RelativePath, kv.Key, StringComparison.OrdinalIgnoreCase))));

                        if (!hasModifiedChild)
                        {
                            actions.Add(new MultiSyncActionItem
                            {
                                Kind = MultiSyncActionKind.DeleteDirectory,
                                RelativePath = dirRel,
                                TargetPeerPath = targetPeer,
                                Reason = $"Folder removed on {ShortFolderName(dirDeletedOn[0])}"
                            });
                        }
                    }
                }
                else
                {
                    string originPeer = dirPresentOn[0];
                    foreach (var targetPeer in onlinePeers.Except(dirPresentOn, StringComparer.OrdinalIgnoreCase))
                    {
                        actions.Add(new MultiSyncActionItem
                        {
                            Kind = MultiSyncActionKind.CreateDirectory,
                            RelativePath = dirRel,
                            SourcePeerPath = originPeer,
                            TargetPeerPath = targetPeer,
                            Reason = $"Folder from {ShortFolderName(originPeer)}"
                        });
                    }
                }
            }

            // Order execution safely: CreateDirectory -> MoveLocal -> DeleteFile -> CopyNew/UpdateExisting -> DeleteDirectory (deepest first)
            var orderedActions = actions
                .OrderBy(a => a.Kind switch
                {
                    MultiSyncActionKind.CreateDirectory => 0,
                    MultiSyncActionKind.MoveLocal => 1,
                    MultiSyncActionKind.DeleteFile => 2,
                    MultiSyncActionKind.CopyNew => 3,
                    MultiSyncActionKind.UpdateExisting => 4,
                    MultiSyncActionKind.DeleteDirectory => 5,
                    _ => 6
                })
                .ThenBy(a => a.Kind == MultiSyncActionKind.DeleteDirectory ? -a.RelativePath.Length : a.RelativePath.Length)
                .ToList();

            return new MultiSyncPlan
            {
                ProfileId = profile.SyncID,
                ProfileName = profile.Name,
                OnlinePeers = onlinePeers,
                OfflinePeers = offlinePeers,
                Actions = orderedActions
            };
        }

        public async Task<bool> ExecuteSyncPlanAsync(
            SyncProfile profile,
            MultiSyncPlan? precomputedPlan,
            IProgress<JobProgress>? progress = null,
            CancellationToken cancellationToken = default,
            AsyncPauseGate? pauseGate = null)
        {
            var appSettings = _stateManager.LoadSettings();
            DitProject? ownerProject = !profile.IsGlobal
                ? _stateManager.LoadProjects().FirstOrDefault(p => string.Equals(p.ProjectId, profile.ProjectId, StringComparison.OrdinalIgnoreCase))
                : null;

            var scannerOptions = new ScannerOptions
            {
                HeavyExtensions = ScannerOptions.ParseCsvList(appSettings.HeavyExts),
                IgnorePatterns = ScannerOptions.ResolveEffectiveIgnores(appSettings, ownerProject, profile),
                ProxyMode = string.IsNullOrWhiteSpace(profile.ProxyMode) ? "Standard (Sync Everything)" : profile.ProxyMode
            };

            var plan = precomputedPlan ?? BuildSyncPlan(profile, scannerOptions);
            if (!string.IsNullOrEmpty(plan.ErrorMessage))
            {
                Console.WriteLine($"[MultiSync] Cannot execute '{profile.Name}': {plan.ErrorMessage}");
                return false;
            }

            if (plan.Actions.Count == 0)
            {
                SaveUpdatedBaselines(profile, plan.OnlinePeers, scannerOptions);
                progress?.Report(new JobProgress
                {
                    TotalFiles = 0,
                    FilesCompleted = 0,
                    TotalBytes = 0,
                    BytesCompleted = 0,
                    Percentage = 100,
                    CurrentAction = "All folders in sync",
                    CurrentFileName = string.Empty
                });
                return true;
            }

            var activeStopwatch = new Stopwatch();
            void OnPauseStateChanged(bool paused)
            {
                if (paused) activeStopwatch.Stop();
                else activeStopwatch.Start();
            }

            if (pauseGate != null) pauseGate.PauseStateChanged += OnPauseStateChanged;
            if (pauseGate == null || !pauseGate.IsPaused) activeStopwatch.Start();

            var mhlByTarget = new Dictionary<string, List<MhlEntry>>(StringComparer.OrdinalIgnoreCase);
            VerificationMode vMode = MasterSyncController.ParseVerificationMode(profile.VerificationMode);
            int maxRetries = profile.HashRetries > 0 ? profile.HashRetries : 3;

            var transferActions = plan.Actions
                .Where(a => a.Kind is MultiSyncActionKind.CopyNew or MultiSyncActionKind.UpdateExisting)
                .ToList();

            int totalFiles = transferActions.Count;
            long totalBytes = transferActions.Sum(a => a.FileSize);
            long totalIoBytes = vMode == VerificationMode.None ? totalBytes : totalBytes * 2;

            int filesCompleted = 0;
            long completedFileBytes = 0;
            long completedIoBytes = 0;
            long lastReportTick = 0;

            void Report(long inFlightCopy, long inFlightIo, string actionLabel, string itemName, bool force = false)
            {
                if (progress == null) return;
                long now = Environment.TickCount64;
                if (!force && now - lastReportTick < 50) return;
                lastReportTick = now;

                long curBytes = Math.Min(totalBytes, completedFileBytes + inFlightCopy);
                long curIo = Math.Min(totalIoBytes, completedIoBytes + inFlightIo);
                double pct = totalIoBytes > 0
                    ? (double)curIo / totalIoBytes * 100.0
                    : 100.0;

                double sec = activeStopwatch.Elapsed.TotalSeconds;
                double speed = sec > 0.05 ? (curIo / 1048576.0) / sec : 0;
                TimeSpan? eta = speed > 0.1 && curIo < totalIoBytes
                    ? TimeSpan.FromSeconds(((totalIoBytes - curIo) / 1048576.0) / speed)
                    : null;

                progress.Report(new JobProgress
                {
                    TotalFiles = totalFiles,
                    FilesCompleted = filesCompleted,
                    TotalBytes = totalBytes,
                    BytesCompleted = curBytes,
                    Percentage = Math.Clamp(pct, 0, 100),
                    SpeedMegabytesPerSecond = speed,
                    EstimatedRemaining = eta,
                    CurrentAction = actionLabel,
                    CurrentFileName = itemName
                });
            }

            try
            {
                foreach (var act in plan.Actions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(cancellationToken);

                    string targetRootNorm = EnsureTrailingSep(Path.GetFullPath(act.TargetPeerPath));
                    string destFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.RelativePath));
                    if (!destFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException($"Blocked path traversal outside target peer: {act.RelativePath}");
                    }

                    switch (act.Kind)
                    {
                        case MultiSyncActionKind.CreateDirectory:
                            Directory.CreateDirectory(destFull);
                            break;

                        case MultiSyncActionKind.MoveLocal:
                        {
                            string oldFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.OldRelativePath));
                            if (oldFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase) && File.Exists(oldFull))
                            {
                                Report(0, 0, "Moving:", act.RelativePath, force: true);
                                Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
                                File.Move(oldFull, destFull, overwrite: true);
                            }
                            break;
                        }

                        case MultiSyncActionKind.DeleteFile:
                            if (File.Exists(destFull))
                            {
                                Report(0, 0, "Deleting:", act.RelativePath, force: true);
                                var attrs = File.GetAttributes(destFull);
                                if ((attrs & FileAttributes.ReadOnly) != 0)
                                {
                                    File.SetAttributes(destFull, attrs & ~FileAttributes.ReadOnly);
                                }
                                File.Delete(destFull);
                            }
                            break;

                        case MultiSyncActionKind.DeleteDirectory:
                            if (Directory.Exists(destFull) && !Directory.EnumerateFileSystemEntries(destFull).Any())
                            {
                                Directory.Delete(destFull, recursive: false);
                            }
                            break;

                        case MultiSyncActionKind.CopyNew:
                        case MultiSyncActionKind.UpdateExisting:
                        {
                            string srcFull = Path.GetFullPath(Path.Combine(act.SourcePeerPath, act.RelativePath));
                            string fileName = Path.GetFileName(srcFull);
                            string verb = act.Kind == MultiSyncActionKind.UpdateExisting ? "Updating:" : "Copying:";
                            Report(0, 0, verb, fileName, force: true);

                            TransferResult? result = null;
                            for (int attempt = 1; attempt <= maxRetries; attempt++)
                            {
                                try
                                {
                                    Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
                                    // Clear ReadOnly on destination before overwrite if needed
                                    if (File.Exists(destFull))
                                    {
                                        var existingAttrs = File.GetAttributes(destFull);
                                        if ((existingAttrs & FileAttributes.ReadOnly) != 0)
                                        {
                                            File.SetAttributes(destFull, existingAttrs & ~FileAttributes.ReadOnly);
                                        }
                                    }

                                    var chunkProg = new InlineProgress<TransferTelemetry>(t =>
                                    {
                                        if (t.Stage == TransferStage.Copying)
                                            Report(t.BytesProcessed, t.BytesProcessed, verb, fileName);
                                        else
                                            Report(t.TotalBytes, t.TotalBytes + t.BytesProcessed, "Verifying:", fileName);
                                    });

                                    result = await _transferEngine.CopyAndVerifyAsync(
                                        srcFull, destFull, vMode, chunkProg, cancellationToken, pauseGate);
                                    break;
                                }
                                catch (IOException ex) when (ex.Message.Contains("HASH_MISMATCH", StringComparison.Ordinal))
                                {
                                    if (attempt == maxRetries) throw;
                                }
                            }

                            if (result != null)
                            {
                                filesCompleted++;
                                completedFileBytes += result.BytesTransferred;
                                completedIoBytes += vMode == VerificationMode.None
                                    ? result.BytesTransferred
                                    : result.BytesTransferred * 2;

                                if (vMode != VerificationMode.None && !string.IsNullOrEmpty(result.HashHex))
                                {
                                    if (!mhlByTarget.TryGetValue(act.TargetPeerPath, out var list))
                                    {
                                        list = new List<MhlEntry>();
                                        mhlByTarget[act.TargetPeerPath] = list;
                                    }

                                    var fi = new FileInfo(destFull);
                                    list.Add(new MhlEntry
                                    {
                                        RelativePath = act.RelativePath,
                                        Size = fi.Length,
                                        HashAlgorithm = result.MhlHashFormat,
                                        HashString = result.HashHex,
                                        LastModifiedUtc = fi.LastWriteTimeUtc.ToString("O"),
                                        CreationDateUtc = fi.CreationTimeUtc.ToString("O")
                                    });
                                }

                                Report(0, 0, verb, fileName, force: true);
                            }
                            break;
                        }
                    }
                }

                // Generate ASC-MHL v2.0 receipts per target peer that received verified files
                foreach (var kv in mhlByTarget)
                {
                    if (kv.Value.Count > 0)
                    {
                        _mhlGenerator.GenerateReceipt(kv.Key, kv.Value, profile.Name);
                    }
                }

                // Persist fresh baseline snapshots for all online peers so future deletions/edits are tracked accurately!
                SaveUpdatedBaselines(profile, plan.OnlinePeers, scannerOptions);
                return true;
            }
            finally
            {
                activeStopwatch.Stop();
                if (pauseGate != null) pauseGate.PauseStateChanged -= OnPauseStateChanged;
            }
        }

        private void SaveUpdatedBaselines(SyncProfile profile, List<string> onlinePeers, ScannerOptions options)
        {
            foreach (var peer in onlinePeers)
            {
                if (!Directory.Exists(peer)) continue;
                var live = _scanner.ScanDirectory(peer, options);
                var snapshot = new Dictionary<string, FileStateEntity>(StringComparer.OrdinalIgnoreCase);

                foreach (var kv in live)
                {
                    snapshot[kv.Key] = new FileStateEntity
                    {
                        Type = kv.Value.IsDirectory ? "Dir" : "File",
                        Size = kv.Value.Size,
                        LastModified = ParseUtc(kv.Value.LastModifiedUtc),
                        Fingerprint = kv.Value.Fingerprint,
                        Classification = kv.Value.Classification.ToString()
                    };
                }

                _stateManager.SaveFolderState(BuildPeerBaselineId(profile, peer), snapshot);
            }
        }

        private static string BuildPeerBaselineId(SyncProfile profile, string peerPath)
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(peerPath));
            string? root = Path.GetPathRoot(normalized);
            string identityToken = normalized.ToUpperInvariant();

            if (!string.IsNullOrEmpty(root) &&
                profile.PeerVolumeSerials.TryGetValue(peerPath, out string? serial) &&
                !string.IsNullOrWhiteSpace(serial))
            {
                string rel = normalized.Substring(root.Length).TrimStart('\\', '/');
                identityToken = $"{serial.ToUpperInvariant()}|{rel.ToUpperInvariant()}";
            }

            ulong hash = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(identityToken));
            return $"{profile.SyncID}_{hash:X16}";
        }

        private sealed record DetectedMove(string OriginPeer, string OldRelPath, string NewRelPath, FileState MovedFile);

        private static List<DetectedMove> DetectLocalMoves(
            List<string> onlinePeers,
            Dictionary<string, Dictionary<string, FileState>> liveStates,
            Dictionary<string, Dictionary<string, FileStateEntity>> baselines)
        {
            var results = new List<DetectedMove>();

            foreach (var peer in onlinePeers)
            {
                var live = liveStates[peer];
                var baseMap = baselines[peer];
                if (baseMap.Count == 0) continue;

                var vanished = baseMap
                    .Where(kv => kv.Value.Type == "File" && kv.Value.Size >= MinRenameOptimizationSize && !live.ContainsKey(kv.Key))
                    .ToList();

                if (vanished.Count == 0) continue;

                var addedCandidates = live
                    .Where(kv => !kv.Value.IsDirectory && kv.Value.Size >= MinRenameOptimizationSize && !baseMap.ContainsKey(kv.Key))
                    .Select(kv => kv.Value)
                    .ToList();

                var usedNewPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var oldKv in vanished)
                {
                    var matches = addedCandidates
                        .Where(c => !usedNewPaths.Contains(c.RelativePath) && SameBaselineSignature(c, oldKv.Value))
                        .ToList();

                    // Only optimize unambiguous 1-to-1 renames
                    if (matches.Count == 1)
                    {
                        usedNewPaths.Add(matches[0].RelativePath);
                        results.Add(new DetectedMove(peer, oldKv.Key, matches[0].RelativePath, matches[0]));
                    }
                }
            }

            return results;
        }

        private static bool SameFileSignature(FileState a, FileState b)
        {
            if (a.Size != b.Size) return false;
            var ta = ParseUtc(a.LastModifiedUtc);
            var tb = ParseUtc(b.LastModifiedUtc);
            return Math.Abs((ta - tb).TotalSeconds) <= TimestampToleranceSeconds;
        }

        private static bool SameBaselineSignature(FileState live, FileStateEntity baseline)
        {
            if (live.Size != baseline.Size) return false;
            var tLive = ParseUtc(live.LastModifiedUtc);
            var tBase = baseline.LastModified.Kind == DateTimeKind.Utc
                ? baseline.LastModified
                : baseline.LastModified.ToUniversalTime();
            return Math.Abs((tLive - tBase).TotalSeconds) <= TimestampToleranceSeconds;
        }

        private static DateTime ParseUtc(string iso)
            => DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

        private static string ShortFolderName(string path)
        {
            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            string? root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(leaf) ? trimmed : $"{root}{leaf}";
        }

        private static string EnsureTrailingSep(string p)
            => p.EndsWith(Path.DirectorySeparatorChar) ? p : p + Path.DirectorySeparatorChar;

        private sealed class InlineProgress<T> : IProgress<T>
        {
            private readonly Action<T> _cb;
            public InlineProgress(Action<T> cb) => _cb = cb;
            public void Report(T value) => _cb(value);
        }
    }
}
