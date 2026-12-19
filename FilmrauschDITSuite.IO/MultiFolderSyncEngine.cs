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
using FilmrauschDITSuite.IO.Media;
using FilmrauschDITSuite.IO.MHL;

namespace FilmrauschDITSuite.IO
{
    /// <summary>
    /// N-Way Smart Mirror Delta Sync Engine with:
    ///   - 3-tier Exclude Override cascade &amp; Smart Bitrate (cached ffprobe) content filtering
    ///   - Offline-shuttle Deletion Tombstones (prevents deleted files resurrecting when an offline drive reconnects)
    ///   - True Dual-Edit Conflict detection (flagged prominently in Dry-Run preview)
    ///   - Whole-Folder Directory.Move + individual File.Move optimization
    ///   - Graceful Locked-File Skip (sharing violations skip &amp; retry next run without aborting the sync)
    /// </summary>
    public class MultiFolderSyncEngine
    {
        private const double TimestampToleranceSeconds = 2.1;
        private const long MinRenameOptimizationSize = 64 * 1024;
        private const int Win32SharingViolation = unchecked((int)0x80070020);
        private const int Win32LockViolation = unchecked((int)0x80070021);

        private readonly DifferentialScanner _scanner = new();
        private readonly TransferEngine _transferEngine = new();
        private readonly AscMhlGenerator _mhlGenerator = new();
        private readonly StateManager _stateManager = new();
        private readonly MediaProbeService _mediaProbe = new();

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

            var liveStates = new Dictionary<string, Dictionary<string, FileState>>(StringComparer.OrdinalIgnoreCase);
            var baselines = new Dictionary<string, Dictionary<string, FileStateEntity>>(StringComparer.OrdinalIgnoreCase);
            var tombstones = _stateManager.LoadDeletionTombstones(profile.SyncID);

            foreach (var peer in onlinePeers)
            {
                var peerBaseline = _stateManager.LoadFolderState(BuildPeerBaselineId(profile, peer));
                baselines[peer] = peerBaseline;
                var peerOptions = customOptions ?? BuildScannerOptionsForProfile(profile, peerBaseline);
                liveStates[peer] = _scanner.ScanDirectory(peer, peerOptions);
            }

            var actions = new List<MultiSyncActionItem>();
            var handledPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // "{peer}|{relPath}"
            var handledDirPrefixes = new List<(string TargetPeer, string OldPrefix, string NewPrefix)>();

            bool isSelectiveFilter = !(profile.IncludeHeavyMedia && profile.IncludeProxies && profile.IncludeOtherFiles) ||
                                     (profile.IncludeHeavyMedia && profile.IncludeProxies && profile.IncludeOtherFiles &&
                                      !string.IsNullOrWhiteSpace(profile.ProxyMode) &&
                                      (profile.ProxyMode.Contains("Proxies Only", StringComparison.OrdinalIgnoreCase) ||
                                       profile.ProxyMode.Contains("Exclude Heavy", StringComparison.OrdinalIgnoreCase)));

            // Phase A0: Whole-Folder Directory.Move detection (only safe when all content categories are scanned;
            // under selective filtering, filtered-out Heavy/Other files inside oldDir must never be moved blindly!)
            var detectedDirMoves = isSelectiveFilter
                ? new List<DetectedDirMove>()
                : DetectWholeDirectoryMoves(onlinePeers, liveStates, baselines);
            foreach (var dm in detectedDirMoves)
            {
                foreach (var targetPeer in onlinePeers)
                {
                    if (string.Equals(targetPeer, dm.OriginPeer, StringComparison.OrdinalIgnoreCase)) continue;

                    bool targetHasOld = liveStates[targetPeer].TryGetValue(dm.OldDirRel, out var oldDirState) && oldDirState.IsDirectory;
                    bool targetHasNew = liveStates[targetPeer].ContainsKey(dm.NewDirRel);

                    if (targetHasOld && !targetHasNew)
                    {
                        actions.Add(new MultiSyncActionItem
                        {
                            Kind = MultiSyncActionKind.MoveDirectory,
                            OldRelativePath = dm.OldDirRel,
                            RelativePath = dm.NewDirRel,
                            SourcePeerPath = dm.OriginPeer,
                            TargetPeerPath = targetPeer,
                            Reason = $"Whole folder renamed on {ShortFolderName(dm.OriginPeer)}"
                        });

                        handledPaths.Add($"{targetPeer}|{dm.OldDirRel}");
                        handledPaths.Add($"{targetPeer}|{dm.NewDirRel}");
                        handledDirPrefixes.Add((targetPeer, dm.OldDirRel + Path.DirectorySeparatorChar, dm.NewDirRel + Path.DirectorySeparatorChar));
                    }
                }
            }

            // Phase A1: Individual local file moves (>=64 KB) for files not already covered by a whole-folder move
            var detectedMoves = DetectLocalMoves(onlinePeers, liveStates, baselines);
            foreach (var mv in detectedMoves)
            {
                foreach (var targetPeer in onlinePeers)
                {
                    if (string.Equals(targetPeer, mv.OriginPeer, StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsCoveredByDirectoryMove(targetPeer, mv.OldRelPath, mv.NewRelPath, handledDirPrefixes)) continue;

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
                        handledPaths.Add($"{targetPeer}|{mv.OldRelPath}");
                        handledPaths.Add($"{targetPeer}|{mv.NewRelPath}");
                    }
                }
            }

            // Gather all unique file relative paths across live scans and baselines
            var allFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var peer in onlinePeers)
            {
                foreach (var kv in liveStates[peer])
                    if (!kv.Value.IsDirectory) allFilePaths.Add(kv.Key);
                foreach (var kv in baselines[peer])
                    if (kv.Value.Type == "File") allFilePaths.Add(kv.Key);
            }

            // Phase B: Evaluate every file path across all online peers
            foreach (var relPath in allFilePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var presentOn = onlinePeers
                    .Where(p => liveStates[p].TryGetValue(relPath, out var fs) && !fs.IsDirectory)
                    .ToList();

                if (presentOn.Count == 0)
                {
                    // If ALL online peers deleted a file that existed in at least one online peer's baseline while
                    // another shuttle drive is currently offline, record a tombstone so the offline drive will not
                    // resurrect the deleted file when it reconnects!
                    if (offlinePeers.Count > 0 &&
                        onlinePeers.Any(p => baselines[p].TryGetValue(relPath, out var bf) && bf.Type == "File") &&
                        !tombstones.ContainsKey(relPath))
                    {
                        tombstones[relPath] = DateTime.UtcNow;
                        _stateManager.SaveDeletionTombstones(profile.SyncID, tombstones);
                    }
                    continue;
                }

                var deletedOn = onlinePeers
                    .Where(p => !liveStates[p].ContainsKey(relPath) &&
                                baselines[p].TryGetValue(relPath, out var bf) &&
                                bf.Type == "File")
                    .ToList();

                // Check Offline-Shuttle Deletion Tombstone:
                // ONLY treat a file as a stale pre-deletion copy if every peer holding it STILL has that exact unchanged
                // file in its own saved baseline (proving that peer was offline when the deletion happened!).
                // If a peer's baseline does NOT contain the file, the user intentionally re-copied it after deletion
                // (even with an older preserved camera timestamp) -> sync it as a new file instead of deleting it!
                bool hasTombstone = tombstones.TryGetValue(relPath, out DateTime tombstonedAtUtc);
                if (deletedOn.Count == 0 && hasTombstone)
                {
                    bool allPresentAreStaleOfflineCopies = presentOn.All(p =>
                        baselines[p].TryGetValue(relPath, out var baseEntry) &&
                        baseEntry.Type == "File" &&
                        SameBaselineSignature(liveStates[p][relPath], baseEntry));

                    if (allPresentAreStaleOfflineCopies)
                    {
                        // Offline shuttle reconnected holding an unchanged pre-deletion copy -> delete instead of resurrecting!
                        foreach (var targetPeer in presentOn)
                        {
                            if (handledPaths.Contains($"{targetPeer}|{relPath}") || IsCoveredByDirectoryMove(targetPeer, relPath, relPath, handledDirPrefixes))
                                continue;

                            actions.Add(new MultiSyncActionItem
                            {
                                Kind = MultiSyncActionKind.DeleteFile,
                                RelativePath = relPath,
                                TargetPeerPath = targetPeer,
                                FileSize = liveStates[targetPeer][relPath].Size,
                                Reason = $"Previously deleted on another drive ({tombstonedAtUtc:dd.MM.yyyy HH:mm} UTC)"
                            });
                        }
                        continue;
                    }
                }

                if (deletedOn.Count > 0)
                {
                    var modifiedSurvivors = presentOn
                        .Where(p =>
                        {
                            if (!baselines[p].TryGetValue(relPath, out var baseEntry) || baseEntry.Type != "File")
                                return true;
                            return !SameBaselineSignature(liveStates[p][relPath], baseEntry);
                        })
                        .ToList();

                    if (modifiedSurvivors.Count == 0)
                    {
                        string deleterName = ShortFolderName(deletedOn[0]);
                        foreach (var targetPeer in presentOn)
                        {
                            if (handledPaths.Contains($"{targetPeer}|{relPath}") || IsCoveredByDirectoryMove(targetPeer, relPath, relPath, handledDirPrefixes))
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

                    presentOn = modifiedSurvivors;
                }

                // Detect True Dual-Edit Conflict: 2+ peers BOTH modified this same file differently since their baseline!
                var peersModifiedSinceBaseline = presentOn
                    .Where(p => baselines[p].TryGetValue(relPath, out var be) && be.Type == "File" && !SameBaselineSignature(liveStates[p][relPath], be))
                    .ToList();

                bool isDualEditConflict = false;
                if (peersModifiedSinceBaseline.Count >= 2)
                {
                    var firstMod = liveStates[peersModifiedSinceBaseline[0]][relPath];
                    isDualEditConflict = peersModifiedSinceBaseline.Skip(1)
                        .Any(p => !SameFileSignature(firstMod, liveStates[p][relPath]));
                }

                string winnerPeer = presentOn
                    .OrderByDescending(p => ParseUtc(liveStates[p][relPath].LastModifiedUtc))
                    .ThenByDescending(p => liveStates[p][relPath].Size)
                    .First();

                var winnerState = liveStates[winnerPeer][relPath];
                string winnerLabel = ShortFolderName(winnerPeer);

                foreach (var targetPeer in onlinePeers)
                {
                    if (string.Equals(targetPeer, winnerPeer, StringComparison.OrdinalIgnoreCase)) continue;
                    if (handledPaths.Contains($"{targetPeer}|{relPath}") || IsCoveredByDirectoryMove(targetPeer, relPath, relPath, handledDirPrefixes))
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
                            IsConflict = isDualEditConflict,
                            Reason = isDualEditConflict
                                ? $"Both drives edited this file since last sync — keeping newer copy from {winnerLabel}"
                                : $"Updated file ({winnerLabel} has newer version)"
                        });
                    }
                }
            }

            // Phase C: Directories
            var allDirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var peer in onlinePeers)
            {
                foreach (var kv in liveStates[peer])
                    if (kv.Value.IsDirectory) allDirPaths.Add(kv.Key);
                foreach (var kv in baselines[peer])
                    if (kv.Value.Type == "Dir") allDirPaths.Add(kv.Key);
            }

            foreach (var dirRel in allDirPaths.OrderBy(d => d.Length))
            {
                var dirPresentOn = onlinePeers.Where(p => liveStates[p].TryGetValue(dirRel, out var ds) && ds.IsDirectory).ToList();
                var dirDeletedOn = onlinePeers.Where(p => !liveStates[p].ContainsKey(dirRel) && baselines[p].TryGetValue(dirRel, out var bd) && bd.Type == "Dir").ToList();

                if (dirPresentOn.Count == 0) continue;

                string dirPrefix = dirRel + Path.DirectorySeparatorChar;
                bool neededByIncomingFiles = actions.Any(a =>
                    a.Kind is MultiSyncActionKind.CopyNew or MultiSyncActionKind.UpdateExisting or MultiSyncActionKind.MoveLocal or MultiSyncActionKind.MoveDirectory &&
                    (a.RelativePath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase) || string.Equals(a.RelativePath, dirRel, StringComparison.OrdinalIgnoreCase)));

                if (dirDeletedOn.Count > 0 && !neededByIncomingFiles)
                {
                    foreach (var targetPeer in dirPresentOn)
                    {
                        if (handledPaths.Contains($"{targetPeer}|{dirRel}") || IsCoveredByDirectoryMove(targetPeer, dirRel, dirRel, handledDirPrefixes))
                            continue;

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
                        if (handledPaths.Contains($"{targetPeer}|{dirRel}") || IsCoveredByDirectoryMove(targetPeer, dirRel, dirRel, handledDirPrefixes))
                            continue;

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

            var orderedActions = actions
                .OrderBy(a => a.Kind switch
                {
                    MultiSyncActionKind.DeleteFile => 0,
                    MultiSyncActionKind.CreateDirectory => 1,
                    MultiSyncActionKind.CopyNew => 2,
                    MultiSyncActionKind.UpdateExisting => 3,
                    MultiSyncActionKind.MoveDirectory => 4,
                    MultiSyncActionKind.MoveLocal => 5,
                    MultiSyncActionKind.DeleteDirectory => 6,
                    _ => 7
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
            AsyncPauseGate? pauseGate = null,
            TransferRecord? auditRecord = null,
            SyncUndoJournal? undoJournal = null)
        {
            var journal = undoJournal ?? new SyncUndoJournal(profile.SyncID, profile.Name);
            var plan = precomputedPlan ?? BuildSyncPlan(profile);
            if (auditRecord != null)
            {
                auditRecord.StartedUtc = DateTime.UtcNow;
                auditRecord.Locations = plan.OnlinePeers.ToList();
                auditRecord.VerificationMode = profile.VerificationMode;
            }
            if (!string.IsNullOrEmpty(plan.ErrorMessage))
            {
                Console.WriteLine($"[MultiSync] Cannot execute '{profile.Name}': {plan.ErrorMessage}");
                if (auditRecord != null)
                {
                    auditRecord.Status = "Failed";
                    auditRecord.CompletedUtc = DateTime.UtcNow;
                }
                return false;
            }

            var tombstones = _stateManager.LoadDeletionTombstones(profile.SyncID);
            var lockedSkipKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // "{peer}|{relPath}"
            var auditFilesByRel = new Dictionary<string, TransferFileRecord>(StringComparer.OrdinalIgnoreCase);

            TransferFileRecord GetOrCreateAuditFile(string relPath, string actionKind, long size, string srcPath)
            {
                string key = $"{actionKind}|{relPath}";
                if (!auditFilesByRel.TryGetValue(key, out var rec))
                {
                    rec = new TransferFileRecord
                    {
                        FileName = Path.GetFileName(relPath),
                        RelativePath = relPath,
                        ActionKind = actionKind,
                        SizeBytes = size,
                        SourcePath = srcPath,
                        IsVideoClip = IsLikelyVideoExtension(Path.GetExtension(relPath))
                    };
                    auditFilesByRel[key] = rec;
                }
                return rec;
            }

            if (plan.Actions.Count == 0)
            {
                SaveUpdatedBaselines(profile, plan.OnlinePeers, lockedSkipKeys);
                if (auditRecord != null)
                {
                    auditRecord.Status = "Completed";
                    auditRecord.CompletedUtc = DateTime.UtcNow;
                    auditRecord.DurationSeconds = Math.Max(0, (auditRecord.CompletedUtc - auditRecord.StartedUtc).TotalSeconds);
                }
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
                // Phase 1: DELETIONS FIRST — stage deleted files into hidden .filmrausch-sync-undo\<runId>\
                // on the same drive (instant O(1) move, 0 extra space) so an aborted sync can be fully undone!
                foreach (var act in plan.Actions.Where(a => a.Kind == MultiSyncActionKind.DeleteFile))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(cancellationToken);

                    string targetRootNorm = EnsureTrailingSep(Path.GetFullPath(act.TargetPeerPath));
                    string destFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.RelativePath));
                    if (!destFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException($"Blocked path traversal outside target peer: {act.RelativePath}");
                    }

                    try
                    {
                        if (File.Exists(destFull))
                        {
                            Report(0, 0, "Deleting:", act.RelativePath, force: true);
                            journal.StageFile(act.TargetPeerPath, act.RelativePath, destFull, isOverwrite: false);
                            if (auditRecord != null)
                            {
                                auditRecord.FilesDeleted++;
                                var af = GetOrCreateAuditFile(act.RelativePath, "Deleted", act.FileSize, destFull);
                                af.Status = "Deleted";
                                if (!af.DestinationPaths.Contains(destFull, StringComparer.OrdinalIgnoreCase))
                                    af.DestinationPaths.Add(destFull);
                            }
                        }
                        if (plan.OfflinePeers.Count > 0)
                        {
                            tombstones[act.RelativePath] = DateTime.UtcNow;
                        }
                        else
                        {
                            tombstones.Remove(act.RelativePath);
                        }
                    }
                    catch (IOException ioEx) when (IsFileLockException(ioEx))
                    {
                        Console.WriteLine($"[Warning] Skipped locked file during delete '{act.RelativePath}': {ioEx.Message}");
                        lockedSkipKeys.Add($"{act.TargetPeerPath}|{act.RelativePath}");
                        if (auditRecord != null)
                        {
                            auditRecord.FilesSkippedLocked++;
                            var af = GetOrCreateAuditFile(act.RelativePath, "SkippedLocked", act.FileSize, destFull);
                            af.Status = "Skipped (Still being copied / locked)";
                            af.ErrorDetail = ioEx.Message;
                        }
                    }
                }

                // Persist tombstones immediately after Phase 1 deletions so a mid-sync cancellation never loses deletion intent
                if (plan.OfflinePeers.Count > 0)
                {
                    _stateManager.SaveDeletionTombstones(profile.SyncID, tombstones);
                }

                // Phase 2A: Ensure new directories exist before copying
                foreach (var act in plan.Actions.Where(a => a.Kind == MultiSyncActionKind.CreateDirectory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string targetRootNorm = EnsureTrailingSep(Path.GetFullPath(act.TargetPeerPath));
                    string destFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.RelativePath));
                    if (!destFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException($"Blocked path traversal outside target peer: {act.RelativePath}");
                    }
                    if (!Directory.Exists(destFull))
                    {
                        Directory.CreateDirectory(destFull);
                        journal.RecordCreatedDirectory(destFull);
                    }
                }

                // Phase 2B: Simultaneous 1 -> N Transfers (grouped by unique source file so each file is read ONCE
                // and written + verified across ALL target drives in parallel!)
                var transferGroups = transferActions
                    .GroupBy(a => $"{Path.GetFullPath(a.SourcePeerPath)}|{a.RelativePath}", StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var group in transferGroups)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(cancellationToken);

                    var groupActions = group.ToList();
                    var firstAct = groupActions[0];
                    string srcFull = Path.GetFullPath(Path.Combine(firstAct.SourcePeerPath, firstAct.RelativePath));
                    string fileName = Path.GetFileName(srcFull);
                    var destFullPaths = new List<string>(groupActions.Count);

                    foreach (var act in groupActions)
                    {
                        string targetRootNorm = EnsureTrailingSep(Path.GetFullPath(act.TargetPeerPath));
                        string destFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.RelativePath));
                        if (!destFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new UnauthorizedAccessException($"Blocked path traversal outside target peer: {act.RelativePath}");
                        }
                        destFullPaths.Add(destFull);
                    }

                    int destCount = destFullPaths.Count;
                    string multiTag = destCount > 1 ? $" (×{destCount} drives)" : string.Empty;
                    string verb = groupActions.All(a => a.Kind == MultiSyncActionKind.UpdateExisting)
                        ? $"Updating{multiTag}:"
                        : $"Copying{multiTag}:";
                    string verifyVerb = $"Verifying{multiTag}:";

                    try
                    {
                        // Active-Write Guard: NEVER copy a file that is still being written by Explorer/NLE
                        // or whose size changed since the sync plan was built!
                        if (IsFileActivelyBeingWritten(srcFull))
                        {
                            throw new IOException(
                                $"Source file '{fileName}' is still being written by another process — skipping until transfer finishes.",
                                Win32SharingViolation);
                        }
                        if (File.Exists(srcFull))
                        {
                            long liveLen = new FileInfo(srcFull).Length;
                            if (liveLen != firstAct.FileSize)
                            {
                                throw new IOException(
                                    $"Source file '{fileName}' changed size ({firstAct.FileSize} -> {liveLen} bytes) — still being copied.",
                                    Win32SharingViolation);
                            }
                        }

                        Report(0, 0, verb, fileName, force: true);

                        // Ensure destination directories exist, NEVER moving pre-existing destination files
                        // until AFTER the .pingpong-temp stream is flushed to physical disk and hash-verified!
                        var wasPreExisting = new bool[groupActions.Count];
                        for (int i = 0; i < groupActions.Count; i++)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destFullPaths[i])!);
                        }

                        TransferResult? result = null;
                        for (int attempt = 1; attempt <= maxRetries; attempt++)
                        {
                            try
                            {
                                var chunkProg = new InlineProgress<TransferTelemetry>(t =>
                                {
                                    long aggProcessed = t.BytesProcessed * destCount;
                                    long aggTotal = t.TotalBytes * destCount;
                                    if (t.Stage == TransferStage.Copying)
                                        Report(aggProcessed, aggProcessed, verb, fileName);
                                    else
                                        Report(aggTotal, aggTotal + aggProcessed, verifyVerb, fileName);
                                });

                                result = await _transferEngine.CopyOneToManyAndVerifyAsync(
                                    srcFull,
                                    destFullPaths,
                                    vMode,
                                    chunkProg,
                                    cancellationToken,
                                    pauseGate,
                                    beforeFinalSwap: (idx, destFull) =>
                                    {
                                        if (File.Exists(destFull))
                                        {
                                            wasPreExisting[idx] = true;
                                            journal.StageFile(groupActions[idx].TargetPeerPath, groupActions[idx].RelativePath, destFull, isOverwrite: true);
                                        }
                                    });
                                break;
                            }
                            catch (IOException ex) when (ex.Message.Contains("HASH_MISMATCH", StringComparison.Ordinal))
                            {
                                if (attempt == maxRetries) throw;
                            }
                        }

                        if (result != null)
                        {
                            tombstones.Remove(firstAct.RelativePath);
                            filesCompleted += destCount;
                            long aggBytes = result.BytesTransferred * destCount;
                            completedFileBytes += aggBytes;
                            completedIoBytes += vMode == VerificationMode.None ? aggBytes : aggBytes * 2;

                            for (int i = 0; i < groupActions.Count; i++)
                            {
                                var act = groupActions[i];
                                string destFull = destFullPaths[i];
                                if (!wasPreExisting[i])
                                {
                                    journal.RecordCreatedFile(destFull);
                                }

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

                                if (auditRecord != null)
                                {
                                    string actionLabel = act.Kind == MultiSyncActionKind.UpdateExisting ? "Updated" : "Copied";
                                    if (act.Kind == MultiSyncActionKind.UpdateExisting) auditRecord.FilesUpdated++;
                                    else auditRecord.FilesCopied++;

                                    var af = GetOrCreateAuditFile(act.RelativePath, actionLabel, result.BytesTransferred, srcFull);
                                    af.HashAlgorithm = vMode == VerificationMode.None ? "None" : result.MhlHashFormat;
                                    af.HashValue = result.HashHex ?? string.Empty;
                                    af.Status = vMode == VerificationMode.None ? "Copied (Unverified)" : $"Verified ({result.MhlHashFormat})";
                                    if (!af.DestinationPaths.Contains(destFull, StringComparer.OrdinalIgnoreCase))
                                        af.DestinationPaths.Add(destFull);
                                }
                            }

                            Report(0, 0, verb, fileName, force: true);
                        }
                    }
                    catch (IOException ioEx) when (IsFileLockException(ioEx))
                    {
                        Console.WriteLine($"[Warning] Skipped in-progress/locked file '{firstAct.RelativePath}': {ioEx.Message}");
                        lockedSkipKeys.Add($"{firstAct.SourcePeerPath}|{firstAct.RelativePath}");
                        foreach (var act in groupActions)
                        {
                            lockedSkipKeys.Add($"{act.TargetPeerPath}|{act.RelativePath}");
                        }
                        if (auditRecord != null)
                        {
                            auditRecord.FilesSkippedLocked++;
                            var af = GetOrCreateAuditFile(firstAct.RelativePath, "SkippedLocked", firstAct.FileSize, srcFull);
                            af.Status = "Skipped (Still being copied / locked)";
                            af.ErrorDetail = ioEx.Message;
                        }
                    }
                }

                // Phase 3: Renames & Moves (MoveDirectory, MoveLocal) — AFTER deletions and copies!
                var moveActions = plan.Actions.Where(a =>
                    a.Kind is MultiSyncActionKind.MoveDirectory or MultiSyncActionKind.MoveLocal);

                foreach (var act in moveActions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(cancellationToken);

                    string targetRootNorm = EnsureTrailingSep(Path.GetFullPath(act.TargetPeerPath));
                    string destFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.RelativePath));
                    if (!destFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException($"Blocked path traversal outside target peer: {act.RelativePath}");
                    }

                    try
                    {
                        if (act.Kind == MultiSyncActionKind.MoveDirectory)
                        {
                            string oldDirFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.OldRelativePath));
                            if (oldDirFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase) &&
                                Directory.Exists(oldDirFull) && !Directory.Exists(destFull))
                            {
                                Report(0, 0, "Moving folder:", act.RelativePath, force: true);
                                Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
                                Directory.Move(oldDirFull, destFull);
                                journal.RecordMovedDirectory(oldDirFull, destFull);
                                if (plan.OfflinePeers.Count > 0 && !string.IsNullOrEmpty(act.OldRelativePath))
                                {
                                    string oldPrefix = act.OldRelativePath + Path.DirectorySeparatorChar;
                                    var peerBase = _stateManager.LoadFolderState(BuildPeerBaselineId(profile, act.TargetPeerPath));
                                    foreach (var kv in peerBase)
                                    {
                                        if (kv.Value.Type == "File" && kv.Key.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                                            tombstones[kv.Key] = DateTime.UtcNow;
                                    }
                                }
                                if (auditRecord != null)
                                {
                                    auditRecord.FilesMoved++;
                                    var af = GetOrCreateAuditFile(act.RelativePath, "Moved", 0, oldDirFull);
                                    af.Status = "Folder Moved";
                                    if (!af.DestinationPaths.Contains(destFull, StringComparer.OrdinalIgnoreCase))
                                        af.DestinationPaths.Add(destFull);
                                }
                            }
                        }
                        else if (act.Kind == MultiSyncActionKind.MoveLocal)
                        {
                            string oldFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.OldRelativePath));
                            if (oldFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase) && File.Exists(oldFull))
                            {
                                Report(0, 0, "Moving:", act.RelativePath, force: true);
                                Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
                                // Guard case-only rename on Windows NTFS/exFAT: staging destFull when oldFull == destFull (case-insensitive)
                                // would move the source file itself into .filmrausch-sync-undo before File.Move runs!
                                if (!string.Equals(oldFull, destFull, StringComparison.OrdinalIgnoreCase) && File.Exists(destFull))
                                {
                                    journal.StageFile(act.TargetPeerPath, act.RelativePath, destFull, isOverwrite: true);
                                }
                                File.Move(oldFull, destFull, overwrite: true);
                                journal.RecordMovedFile(oldFull, destFull);
                                if (plan.OfflinePeers.Count > 0 &&
                                    !string.IsNullOrEmpty(act.OldRelativePath) &&
                                    !string.Equals(act.OldRelativePath, act.RelativePath, StringComparison.OrdinalIgnoreCase))
                                {
                                    tombstones[act.OldRelativePath] = DateTime.UtcNow;
                                }
                                if (auditRecord != null)
                                {
                                    auditRecord.FilesMoved++;
                                    var af = GetOrCreateAuditFile(act.RelativePath, "Moved", act.FileSize, oldFull);
                                    af.Status = "Moved";
                                    if (!af.DestinationPaths.Contains(destFull, StringComparer.OrdinalIgnoreCase))
                                        af.DestinationPaths.Add(destFull);
                                }
                            }
                        }
                    }
                    catch (IOException ioEx) when (IsFileLockException(ioEx))
                    {
                        Console.WriteLine($"[Warning] Skipped locked file during move '{act.RelativePath}': {ioEx.Message}");
                        lockedSkipKeys.Add($"{act.TargetPeerPath}|{act.RelativePath}");
                        if (auditRecord != null)
                        {
                            auditRecord.FilesSkippedLocked++;
                            var af = GetOrCreateAuditFile(act.RelativePath, "SkippedLocked", act.FileSize, destFull);
                            af.Status = "Skipped (Still being copied / locked)";
                            af.ErrorDetail = ioEx.Message;
                        }
                    }
                }

                // Phase 4: Empty Directory Deletions (deepest first, after all files inside have been deleted/moved)
                foreach (var act in plan.Actions.Where(a => a.Kind == MultiSyncActionKind.DeleteDirectory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string targetRootNorm = EnsureTrailingSep(Path.GetFullPath(act.TargetPeerPath));
                    string destFull = Path.GetFullPath(Path.Combine(act.TargetPeerPath, act.RelativePath));
                    if (!destFull.StartsWith(targetRootNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException($"Blocked path traversal outside target peer: {act.RelativePath}");
                    }
                    try
                    {
                        if (Directory.Exists(destFull) && !Directory.EnumerateFileSystemEntries(destFull).Any())
                        {
                            Directory.Delete(destFull, recursive: false);
                            journal.RecordDeletedDirectory(destFull);
                        }
                    }
                    catch (IOException ioEx) when (IsFileLockException(ioEx))
                    {
                        lockedSkipKeys.Add($"{act.TargetPeerPath}|{act.RelativePath}");
                    }
                }

                foreach (var kv in mhlByTarget)
                {
                    if (kv.Value.Count > 0)
                    {
                        string mhlPath = _mhlGenerator.GenerateReceipt(kv.Key, kv.Value, profile.Name);
                        if (auditRecord != null && !string.IsNullOrEmpty(mhlPath))
                        {
                            auditRecord.MhlPaths.Add(mhlPath);
                        }
                    }
                }

                // Prune tombstones older than 180 days to keep state compact, then persist
                var cutoff = DateTime.UtcNow.AddDays(-180);
                var cleanedTombstones = tombstones
                    .Where(kv => kv.Value >= cutoff)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                _stateManager.SaveDeletionTombstones(profile.SyncID, cleanedTombstones);

                SaveUpdatedBaselines(profile, plan.OnlinePeers, lockedSkipKeys);

                // Sync completed cleanly -> permanently purge the temporary .filmrausch-sync-undo staging folders!
                journal.CleanupStaging();

                if (auditRecord != null)
                {
                    auditRecord.CompletedUtc = DateTime.UtcNow;
                    auditRecord.DurationSeconds = Math.Max(0.01, activeStopwatch.Elapsed.TotalSeconds);
                    auditRecord.TotalBytesTransferred = completedFileBytes;
                    auditRecord.AverageSpeedMBps = auditRecord.DurationSeconds > 0.05 && completedFileBytes > 0
                        ? (completedFileBytes / 1048576.0) / auditRecord.DurationSeconds
                        : 0;
                    auditRecord.Status = auditRecord.FilesSkippedLocked > 0 ? "Partial" : "Completed";
                    auditRecord.Files = auditFilesByRel.Values.ToList();
                }
                return true;
            }
            finally
            {
                activeStopwatch.Stop();
                if (pauseGate != null) pauseGate.PauseStateChanged -= OnPauseStateChanged;
            }
        }

        private static readonly HashSet<string> _videoClipExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mxf", ".mov", ".mp4", ".m4v", ".braw", ".r3d", ".ari", ".arx", ".crm", ".mts", ".m2ts", ".avi", ".mkv"
        };

        private static bool IsLikelyVideoExtension(string ext) => !string.IsNullOrEmpty(ext) && _videoClipExts.Contains(ext);

        private ScannerOptions BuildScannerOptionsForProfile(SyncProfile profile, Dictionary<string, FileStateEntity>? cachedBaseline)
        {
            var appSettings = _stateManager.LoadSettings();
            DitProject? ownerProject = !profile.IsGlobal
                ? _stateManager.LoadProjects().FirstOrDefault(p => string.Equals(p.ProjectId, profile.ProjectId, StringComparison.OrdinalIgnoreCase))
                : null;

            double threshold = double.TryParse(appSettings.BitrateThreshold, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && parsed > 0
                ? parsed
                : 12.0;

            return new ScannerOptions
            {
                HeavyExtensions = ScannerOptions.ParseCsvList(appSettings.HeavyExts),
                IgnorePatterns = ScannerOptions.ResolveEffectiveIgnores(appSettings, ownerProject, profile),
                IncludeHeavyMedia = profile.IncludeHeavyMedia,
                IncludeProxies = profile.IncludeProxies,
                IncludeOtherFiles = profile.IncludeOtherFiles,
                ProxyMode = string.IsNullOrWhiteSpace(profile.ProxyMode) ? "Standard (Sync Everything)" : profile.ProxyMode,
                BitrateThresholdMbps = threshold,
                CachedBaseline = cachedBaseline,
                BitrateProber = _mediaProbe.IsFfprobeAvailable ? _mediaProbe.ProbeBitrateMbps : null
            };
        }

        private void SaveUpdatedBaselines(SyncProfile profile, List<string> onlinePeers, HashSet<string> lockedSkipKeys)
        {
            var existingPeers = onlinePeers.Where(Directory.Exists).ToList();
            if (existingPeers.Count == 0) return;

            var prevBaselinesByPeer = new Dictionary<string, Dictionary<string, FileStateEntity>>(StringComparer.OrdinalIgnoreCase);
            var liveByPeer = new Dictionary<string, Dictionary<string, FileState>>(StringComparer.OrdinalIgnoreCase);
            var allRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var peer in existingPeers)
            {
                var prevBaseline = _stateManager.LoadFolderState(BuildPeerBaselineId(profile, peer));
                var options = BuildScannerOptionsForProfile(profile, prevBaseline);
                var live = _scanner.ScanDirectory(peer, options);

                prevBaselinesByPeer[peer] = prevBaseline;
                liveByPeer[peer] = live;

                foreach (var k in live.Keys) allRelPaths.Add(k);
                foreach (var k in prevBaseline.Keys) allRelPaths.Add(k);
            }

            // Detect any path whose live state currently differs across online peers (e.g., a user moved,
            // renamed, created, modified, or deleted a file on one peer while this sync was in flight).
            // For those inconsistent paths we MUST preserve each peer's previous baseline entry instead of
            // overwriting it with the divergent live state — otherwise the follow-up pass / Watchdog cannot
            // see the vanished+added pair needed to detect MoveLocal / MoveDirectory / DeleteFile!
            var inconsistentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existingPeers.Count >= 2)
            {
                foreach (var relPath in allRelPaths)
                {
                    if (!IsPathConsistentAcrossPeers(relPath, existingPeers, liveByPeer))
                    {
                        inconsistentPaths.Add(relPath);
                    }
                }
            }

            foreach (var peer in existingPeers)
            {
                var prevBaseline = prevBaselinesByPeer[peer];
                var live = liveByPeer[peer];
                var snapshot = new Dictionary<string, FileStateEntity>(StringComparer.OrdinalIgnoreCase);

                foreach (var relPath in allRelPaths)
                {
                    if (lockedSkipKeys.Contains($"{peer}|{relPath}") || inconsistentPaths.Contains(relPath))
                    {
                        // Preserve previous baseline entry so locked or concurrently modified/moved/deleted
                        // paths are accurately detected and synced on the follow-up pass!
                        if (prevBaseline.TryGetValue(relPath, out var oldEntry))
                            snapshot[relPath] = oldEntry;
                        continue;
                    }

                    if (live.TryGetValue(relPath, out var liveState))
                    {
                        snapshot[relPath] = new FileStateEntity
                        {
                            Type = liveState.IsDirectory ? "Dir" : "File",
                            Size = liveState.Size,
                            LastModified = ParseUtc(liveState.LastModifiedUtc),
                            Fingerprint = liveState.Fingerprint,
                            Classification = liveState.Classification.ToString(),
                            CachedBitrateMbps = liveState.BitrateMbps ?? (prevBaseline.TryGetValue(relPath, out var prev) ? prev.CachedBitrateMbps : null)
                        };
                    }
                }

                _stateManager.SaveFolderState(BuildPeerBaselineId(profile, peer), snapshot);
            }
        }

        private static bool IsPathConsistentAcrossPeers(
            string relPath,
            List<string> peers,
            Dictionary<string, Dictionary<string, FileState>> liveByPeer)
        {
            bool firstHas = liveByPeer[peers[0]].TryGetValue(relPath, out var firstState);
            for (int i = 1; i < peers.Count; i++)
            {
                bool has = liveByPeer[peers[i]].TryGetValue(relPath, out var state);
                if (has != firstHas) return false;
                if (!has) continue;

                if (state!.IsDirectory != firstState!.IsDirectory) return false;
                if (!state.IsDirectory)
                {
                    if (state.Size != firstState.Size) return false;
                    if (!string.IsNullOrEmpty(state.Fingerprint) && !string.IsNullOrEmpty(firstState.Fingerprint))
                    {
                        if (!string.Equals(state.Fingerprint, firstState.Fingerprint, StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    else
                    {
                        if (Math.Abs((ParseUtc(state.LastModifiedUtc) - ParseUtc(firstState.LastModifiedUtc)).TotalSeconds) > 2.0)
                            return false;
                    }
                }
            }

            return true;
        }

        private sealed record DetectedDirMove(string OriginPeer, string OldDirRel, string NewDirRel);

        private static List<DetectedDirMove> DetectWholeDirectoryMoves(
            List<string> onlinePeers,
            Dictionary<string, Dictionary<string, FileState>> liveStates,
            Dictionary<string, Dictionary<string, FileStateEntity>> baselines)
        {
            var results = new List<DetectedDirMove>();

            foreach (var peer in onlinePeers)
            {
                var live = liveStates[peer];
                var baseMap = baselines[peer];
                if (baseMap.Count == 0) continue;

                var vanishedDirs = baseMap
                    .Where(kv => kv.Value.Type == "Dir" && !live.ContainsKey(kv.Key))
                    .Select(kv => kv.Key)
                    .OrderBy(d => d.Length)
                    .ToList();

                var addedDirs = live
                    .Where(kv => kv.Value.IsDirectory && !baseMap.ContainsKey(kv.Key))
                    .Select(kv => kv.Key)
                    .ToList();

                if (vanishedDirs.Count == 0 || addedDirs.Count == 0) continue;

                var usedNewDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var oldDir in vanishedDirs)
                {
                    string oldPrefix = oldDir + Path.DirectorySeparatorChar;
                    var oldFiles = baseMap
                        .Where(kv => kv.Value.Type == "File" && kv.Key.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                        .ToDictionary(kv => kv.Key.Substring(oldPrefix.Length), kv => kv.Value, StringComparer.OrdinalIgnoreCase);

                    if (oldFiles.Count == 0) continue; // Only match populated directories with exact file-tree fingerprint

                    var matchingNewDirs = new List<string>();
                    foreach (var newDir in addedDirs)
                    {
                        if (usedNewDirs.Contains(newDir)) continue;
                        string newPrefix = newDir + Path.DirectorySeparatorChar;

                        var newFiles = live
                            .Where(kv => !kv.Value.IsDirectory && kv.Key.StartsWith(newPrefix, StringComparison.OrdinalIgnoreCase))
                            .ToDictionary(kv => kv.Key.Substring(newPrefix.Length), kv => kv.Value, StringComparer.OrdinalIgnoreCase);

                        if (newFiles.Count == oldFiles.Count &&
                            oldFiles.All(of => newFiles.TryGetValue(of.Key, out var nf) && SameBaselineSignature(nf, of.Value)))
                        {
                            matchingNewDirs.Add(newDir);
                        }
                    }

                    if (matchingNewDirs.Count == 1)
                    {
                        usedNewDirs.Add(matchingNewDirs[0]);
                        results.Add(new DetectedDirMove(peer, oldDir, matchingNewDirs[0]));
                    }
                }
            }

            return results;
        }

        private static bool IsCoveredByDirectoryMove(
            string targetPeer,
            string relPathA,
            string relPathB,
            List<(string TargetPeer, string OldPrefix, string NewPrefix)> dirMoves)
        {
            foreach (var dm in dirMoves)
            {
                if (!string.Equals(dm.TargetPeer, targetPeer, StringComparison.OrdinalIgnoreCase)) continue;
                if (relPathA.StartsWith(dm.OldPrefix, StringComparison.OrdinalIgnoreCase) ||
                    relPathA.StartsWith(dm.NewPrefix, StringComparison.OrdinalIgnoreCase) ||
                    relPathB.StartsWith(dm.OldPrefix, StringComparison.OrdinalIgnoreCase) ||
                    relPathB.StartsWith(dm.NewPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsFileLockException(IOException ex)
            => ex.HResult == Win32SharingViolation || ex.HResult == Win32LockViolation;

        /// <summary>
        /// Probes whether another process (e.g. Windows Explorer, NLE, camera transfer) currently holds an open handle
        /// on the file. Requesting FileShare.None fails immediately with a sharing violation even when Explorer
        /// opens the file with FileShare.Read!
        /// </summary>
        public static bool IsFileActivelyBeingWritten(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath)) return false;
                // FileAccess.Read + FileShare.Read:
                // - FAILS with SharingViolation if ANY process has the file open for WRITING (Explorer copy, offload, render)
                // - SUCCEEDS if another process only has the file open for READING (Resolve, BRAW Player, Explorer preview)
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return false;
            }
            catch (IOException ex) when (IsFileLockException(ex))
            {
                return true;
            }
            catch
            {
                return false;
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
