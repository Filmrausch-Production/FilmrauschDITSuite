using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO
{
    public sealed record HousekeepingReport(
        int TempItemsRemoved,
        int OrphanedStateFilesRemoved,
        int StaleUndoAndProxyTmpRemoved,
        int MediaCacheFilesPruned,
        int TombstonesCompacted,
        long BytesFreed)
    {
        public int TotalItemsRemoved =>
            TempItemsRemoved + OrphanedStateFilesRemoved + StaleUndoAndProxyTmpRemoved + MediaCacheFilesPruned;

        public string Summary =>
            TotalItemsRemoved == 0 && TombstonesCompacted == 0
                ? "Workspace is already spotless (0 stale files found)."
                : $"Cleaned {TotalItemsRemoved} stale file(s) ({BytesFreed / (1024.0 * 1024.0):F1} MB freed)" +
                  (TombstonesCompacted > 0 ? $" • compacted {TombstonesCompacted} old tombstone(s)" : string.Empty) + ".";
    }

    /// <summary>
    /// Automatic long-term self-cleaning housekeeping service that keeps Filmrausch DIT Suite
    /// spotless even after years of continuous production use:
    /// 1. Removes orphaned %TEMP% files (BRAW WAVs, strip temp dirs, UAC helper JSONs).
    /// 2. Cleans stale .filmrausch-sync-undo\ folders &amp; *.fr_proxy_tmp* leftovers after crashes.
    /// 3. Deletes orphaned State_*.json / Tombstones_*.json belonging to deleted Sync Profiles
    ///    and compacts tombstones older than 90 days when all peers are online.
    /// 4. Enforces an automatic LRU size/age cap on MediaCache (500 MB / 90 days).
    /// </summary>
    public sealed class HousekeepingService
    {
        private readonly string _appDataDir;
        private readonly string _tempDir;

        public HousekeepingService(string? appDataDirOverride = null, string? tempDirOverride = null)
        {
            _appDataDir = appDataDirOverride ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FilmrauschDITSuite");
            _tempDir = tempDirOverride ?? Path.GetTempPath();
        }

        public HousekeepingReport RunCleanup(
            IEnumerable<SyncProfile> activeSyncProfiles,
            IEnumerable<ProxyWatchFolder> activeProxyFolders,
            StateManager? stateManager = null,
            bool aggressiveManualClean = false,
            long maxMediaCacheBytes = 500L * 1024 * 1024,
            int maxMediaCacheAgeDays = 90,
            bool hasActiveOperations = false)
        {
            long bytesFreed = 0;
            // Never use age 0 on live temp / undo / proxy artifacts while a sync, offload, or proxy job is running!
            int tempMinAgeHours = aggressiveManualClean ? (hasActiveOperations ? 2 : 0) : 12;
            int driveMinAgeHours = aggressiveManualClean ? (hasActiveOperations ? 2 : 0) : 24;

            int tempRemoved = CleanTempLeftovers(tempMinAgeHours, ref bytesFreed);
            tempRemoved += CleanOldFeedbackDrafts(maxAgeDays: 30, ref bytesFreed);

            var profiles = activeSyncProfiles?.ToList() ?? new List<SyncProfile>();
            var proxyFolders = activeProxyFolders?.ToList() ?? new List<ProxyWatchFolder>();

            int orphanedStateRemoved = CleanOrphanedStateAndTombstoneFiles(profiles, ref bytesFreed);
            int tombstonesCompacted = stateManager != null ? CompactOldTombstones(profiles, stateManager, maxAgeDays: 90) : 0;

            var rootsToSweep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in profiles)
            {
                foreach (var peer in p.PeerFolders)
                {
                    if (!string.IsNullOrWhiteSpace(peer) && Directory.Exists(peer)) rootsToSweep.Add(peer);
                }
            }
            foreach (var wf in proxyFolders)
            {
                if (!string.IsNullOrWhiteSpace(wf.SourceFolderPath) && Directory.Exists(wf.SourceFolderPath))
                    rootsToSweep.Add(wf.SourceFolderPath);
                if (!string.IsNullOrWhiteSpace(wf.CustomOutputRoot) && Directory.Exists(wf.CustomOutputRoot))
                    rootsToSweep.Add(wf.CustomOutputRoot);
            }

            int staleDriveArtifacts = CleanStaleDriveLeftovers(rootsToSweep, driveMinAgeHours, ref bytesFreed);
            int cachePruned = PruneMediaCache(
                aggressiveManualClean ? 0 : maxMediaCacheBytes,
                aggressiveManualClean ? 0 : maxMediaCacheAgeDays,
                ref bytesFreed);

            return new HousekeepingReport(
                tempRemoved,
                orphanedStateRemoved,
                staleDriveArtifacts,
                cachePruned,
                tombstonesCompacted,
                bytesFreed);
        }

        private int CleanTempLeftovers(int minAgeHours, ref long bytesFreed)
        {
            int removed = 0;
            if (!Directory.Exists(_tempDir)) return 0;
            DateTime cutoff = DateTime.UtcNow.AddHours(-minAgeHours);

            string[] filePatterns = { "fr_braw_audio_*.wav", "filmrausch_ff_*.json", "fr_drawtext_*.txt", "fr_lut_*.cube" };
            foreach (var pattern in filePatterns)
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(_tempDir, pattern))
                    {
                        try
                        {
                            var fi = new FileInfo(file);
                            if (minAgeHours == 0 || fi.LastWriteTimeUtc < cutoff)
                            {
                                long len = fi.Length;
                                fi.Delete();
                                bytesFreed += len;
                                removed++;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            string[] dirPatterns = { "fr_strip_*", "fr_braw_strip_*" };
            foreach (var pattern in dirPatterns)
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(_tempDir, pattern))
                    {
                        try
                        {
                            var di = new DirectoryInfo(dir);
                            if (minAgeHours == 0 || di.LastWriteTimeUtc < cutoff)
                            {
                                bytesFreed += ComputeDirSize(dir);
                                Directory.Delete(dir, recursive: true);
                                removed++;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return removed;
        }

        private int CleanOldFeedbackDrafts(int maxAgeDays, ref long bytesFreed)
        {
            int removed = 0;
            string feedbackDir = Path.Combine(_appDataDir, "Feedback");
            if (!Directory.Exists(feedbackDir)) return 0;
            DateTime cutoff = DateTime.UtcNow.AddDays(-maxAgeDays);
            try
            {
                foreach (var file in Directory.EnumerateFiles(feedbackDir, "feedback_*.txt"))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.LastWriteTimeUtc < cutoff)
                        {
                            long len = fi.Length;
                            fi.Delete();
                            bytesFreed += len;
                            removed++;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return removed;
        }

        private int CleanOrphanedStateAndTombstoneFiles(List<SyncProfile> activeProfiles, ref long bytesFreed)
        {
            int removed = 0;
            if (!Directory.Exists(_appDataDir)) return 0;

            var validProfileIds = new HashSet<string>(
                activeProfiles.Select(p => SanitizeId(p.SyncID)),
                StringComparer.OrdinalIgnoreCase);

            // Build valid State_<folderId> tokens referenced by active profiles
            var validStateTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in activeProfiles)
            {
                validStateTokens.Add(SanitizeId(p.SyncID));
                foreach (var peer in p.PeerFolders)
                {
                    validStateTokens.Add(SanitizeId($"{p.SyncID}_{peer}"));
                }
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(_appDataDir, "Tombstones_*.json"))
                {
                    string stem = Path.GetFileNameWithoutExtension(file);
                    string idPart = stem.Substring("Tombstones_".Length);
                    if (!validProfileIds.Contains(idPart))
                    {
                        try
                        {
                            long len = new FileInfo(file).Length;
                            File.Delete(file);
                            bytesFreed += len;
                            removed++;
                        }
                        catch { }
                    }
                }

                // Only prune State_*.json if we have active profiles loaded (or confirmed empty list)
                foreach (var file in Directory.EnumerateFiles(_appDataDir, "State_*.json"))
                {
                    string stem = Path.GetFileNameWithoutExtension(file);
                    string idPart = stem.Substring("State_".Length);
                    bool belongsToActive = validProfileIds.Any(pid => idPart.StartsWith(pid, StringComparison.OrdinalIgnoreCase))
                                           || validStateTokens.Contains(idPart);
                    if (!belongsToActive)
                    {
                        try
                        {
                            long len = new FileInfo(file).Length;
                            File.Delete(file);
                            bytesFreed += len;
                            removed++;
                        }
                        catch { }
                    }
                }
            }
            catch { }

            return removed;
        }

        private static int CompactOldTombstones(List<SyncProfile> activeProfiles, StateManager stateManager, int maxAgeDays)
        {
            int compacted = 0;
            DateTime cutoff = DateTime.UtcNow.AddDays(-maxAgeDays);

            foreach (var p in activeProfiles)
            {
                try
                {
                    // Only compact tombstones when ALL peer folders of the profile are online simultaneously
                    if (p.PeerFolders.Count < 2 || !p.PeerFolders.All(Directory.Exists))
                        continue;

                    var tombstones = stateManager.LoadDeletionTombstones(p.SyncID);
                    if (tombstones.Count == 0) continue;

                    var expired = tombstones.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
                    if (expired.Count > 0)
                    {
                        foreach (var k in expired) tombstones.Remove(k);
                        stateManager.SaveDeletionTombstones(p.SyncID, tombstones);
                        compacted += expired.Count;
                    }
                }
                catch { }
            }
            return compacted;
        }

        private static int CleanStaleDriveLeftovers(IEnumerable<string> roots, int minAgeHours, ref long bytesFreed)
        {
            int removed = 0;
            DateTime cutoff = DateTime.UtcNow.AddHours(-minAgeHours);

            foreach (var root in roots)
            {
                // 1. Stale .filmrausch-sync-undo folders
                try
                {
                    string undoDir = Path.Combine(root, ".filmrausch-sync-undo");
                    if (Directory.Exists(undoDir))
                    {
                        foreach (var runDir in Directory.EnumerateDirectories(undoDir))
                        {
                            try
                            {
                                var di = new DirectoryInfo(runDir);
                                if (minAgeHours == 0 || di.LastWriteTimeUtc < cutoff)
                                {
                                    bytesFreed += ComputeDirSize(runDir);
                                    Directory.Delete(runDir, recursive: true);
                                    removed++;
                                }
                            }
                            catch { }
                        }
                        if (!Directory.EnumerateFileSystemEntries(undoDir).Any())
                        {
                            Directory.Delete(undoDir);
                        }
                    }
                }
                catch { }

                // 2. Orphaned *.fr_proxy_tmp* partial proxy files (top 4 levels)
                try
                {
                    foreach (var tmpFile in SafeEnumerateProxyTemps(root, maxDepth: 4))
                    {
                        try
                        {
                            var fi = new FileInfo(tmpFile);
                            if (minAgeHours == 0 || fi.LastWriteTimeUtc < cutoff)
                            {
                                long len = fi.Length;
                                fi.Delete();
                                bytesFreed += len;
                                removed++;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return removed;
        }

        private int PruneMediaCache(long maxBytes, int maxAgeDays, ref long bytesFreed)
        {
            string cacheDir = Path.Combine(_appDataDir, "MediaCache");
            if (!Directory.Exists(cacheDir)) return 0;

            int pruned = 0;
            DateTime ageCutoff = DateTime.UtcNow.AddDays(-maxAgeDays);

            var files = new List<FileInfo>();
            try
            {
                foreach (var path in Directory.EnumerateFiles(cacheDir))
                {
                    try { files.Add(new FileInfo(path)); } catch { }
                }
            }
            catch { return 0; }

            // 1. Delete entries older than maxAgeDays (or all if maxBytes == 0)
            var remaining = new List<FileInfo>();
            foreach (var fi in files)
            {
                if (maxBytes == 0 || fi.LastWriteTimeUtc < ageCutoff)
                {
                    try
                    {
                        long len = fi.Length;
                        fi.Delete();
                        bytesFreed += len;
                        pruned++;
                    }
                    catch { }
                }
                else
                {
                    remaining.Add(fi);
                }
            }

            // 2. Enforce total size cap (LRU: evict oldest LastWriteTimeUtc first)
            long totalBytes = remaining.Sum(f => f.Length);
            if (totalBytes > maxBytes)
            {
                foreach (var fi in remaining.OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (totalBytes <= maxBytes) break;
                    try
                    {
                        long len = fi.Length;
                        fi.Delete();
                        totalBytes -= len;
                        bytesFreed += len;
                        pruned++;
                    }
                    catch { }
                }
            }

            return pruned;
        }

        private static IEnumerable<string> SafeEnumerateProxyTemps(string root, int maxDepth)
        {
            var stack = new Stack<(string Dir, int Depth)>();
            stack.Push((root, 0));
            string[] tempPatterns = { "*.fr_proxy_tmp*", "*.pingpong-temp", "*.offload-temp", "*.cloud-temp", ".fr_ro_probe_*" };
            while (stack.Count > 0)
            {
                var (cur, depth) = stack.Pop();
                foreach (var pat in tempPatterns)
                {
                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(cur, pat); } catch { continue; }
                    foreach (var f in files) yield return f;
                }

                if (depth >= maxDepth) continue;
                IEnumerable<string> dirs;
                try { dirs = Directory.EnumerateDirectories(cur); } catch { continue; }
                foreach (var d in dirs)
                {
                    string leaf = Path.GetFileName(d);
                    if (string.Equals(leaf, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, ".filmrausch-sync-undo", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stack.Push((d, depth + 1));
                }
            }
        }

        private static long ComputeDirSize(string dir)
        {
            long sum = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { sum += new FileInfo(f).Length; } catch { }
                }
            }
            catch { }
            return sum;
        }

        private static string SanitizeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "default";
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(id.Where(ch => !invalid.Contains(ch) && ch != '.' && ch != '/' && ch != '\\').ToArray());
            return string.IsNullOrWhiteSpace(cleaned) ? "default" : cleaned;
        }
    }
}
