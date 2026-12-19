using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;

namespace FilmrauschDITSuite.Hardware
{
    public enum WatchdogTriggerReason
    {
        FileChanged,
        OfflineFolderCameOnline
    }

    public class ProfileWatchdog : IDisposable
    {
        private static readonly HashSet<string> IgnoredSegments = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pingpong-sync-id",
            ".filmrausch-sync-id",
            ".filmrausch-sync-undo",
            "ascmhl",
            "CacheClip",
            "Media Cache",
            "TRASH",
            "$RECYCLE.BIN",
            "System Volume Information",
            ".Spotlight-V100",
            ".fseventsd",
            ".Trashes",
            ".DS_Store",
            "Thumbs.db"
        };

        private readonly Dictionary<string, FileSystemWatcher> _watchersByPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (long Size, DateTime LastWriteUtc)> _pendingFiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Timers.Timer _debounceTimer;
        private readonly System.Timers.Timer _availabilityPollTimer;
        private readonly object _lock = new();
        private readonly string[] _customIgnorePatterns;
        private readonly int _debounceMs;
        private readonly int _settlePollMs;
        private List<string> _configuredPeerPaths;
        private WatchdogTriggerReason _pendingTriggerReason = WatchdogTriggerReason.FileChanged;
        private bool _disposed;
        private long _suppressedUntilTick;
        private volatile bool _isSuppressed;

        public string ProfileId { get; }
        public IReadOnlyList<string> MonitoredPaths
        {
            get
            {
                lock (_lock) return _watchersByPath.Keys.ToList();
            }
        }

        // Healthy as long as at least one peer path is configured (can wait for offline drives to plug in!)
        public bool IsHealthy => _configuredPeerPaths.Count > 0;

        public event Action<string>? SyncTriggered;
        public event Action<string, WatchdogTriggerReason>? SyncTriggeredWithReason;

        public ProfileWatchdog(
            string profileId,
            IEnumerable<string> peerPaths,
            IEnumerable<string>? customIgnorePatterns = null,
            int debounceMs = 5000,
            int settlePollMs = 2000)
        {
            ProfileId = profileId;
            _customIgnorePatterns = customIgnorePatterns?.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray() ?? Array.Empty<string>();
            _debounceMs = Math.Max(200, debounceMs);
            _settlePollMs = Math.Max(150, settlePollMs);
            _configuredPeerPaths = NormalizePaths(peerPaths);

            _debounceTimer = new System.Timers.Timer(_debounceMs) { AutoReset = false };
            _debounceTimer.Elapsed += (_, _) => OnDebounceElapsed();

            // Initial attach to currently online folders (do not trigger auto-sync on initial arming)
            lock (_lock)
            {
                foreach (var path in _configuredPeerPaths)
                {
                    if (Directory.Exists(path))
                    {
                        TryAttachWatcherLocked(path);
                    }
                }
            }

            // Lightweight 4-second check for non-USB mounts (NAS, Google Drive, newly created folders)
            _availabilityPollTimer = new System.Timers.Timer(4000) { AutoReset = true };
            _availabilityPollTimer.Elapsed += (_, _) => RefreshPeerAvailability(null);
            _availabilityPollTimer.Start();
        }

        public ProfileWatchdog(string profileId, string sourcePath, IEnumerable<string>? customIgnorePatterns = null)
            : this(profileId, new[] { sourcePath }, customIgnorePatterns)
        {
        }

        public ProfileWatchdog(string profileName, string sideA, string sideB)
            : this(profileName, new[] { sideA, sideB }, null)
        {
        }

        /// <summary>
        /// Checks all configured peer paths for Offline -> Online (or Online -> Offline) transitions.
        /// When a previously offline folder comes online and at least 2 peers are online, triggers an auto-sync check.
        /// Returns true if a sync check was triggered.
        /// </summary>
        public bool RefreshPeerAvailability(IEnumerable<string>? updatedPeerPaths = null, int triggerDelayMs = 2000)
        {
            bool newlyCameOnline = false;
            int onlineCount;

            lock (_lock)
            {
                if (_disposed) return false;

                if (updatedPeerPaths != null)
                {
                    _configuredPeerPaths = NormalizePaths(updatedPeerPaths);
                }

                // 1. Detach watchers for paths removed from profile or now offline
                var currentKeys = _watchersByPath.Keys.ToList();
                foreach (var existingPath in currentKeys)
                {
                    bool stillConfigured = _configuredPeerPaths.Contains(existingPath, StringComparer.OrdinalIgnoreCase);
                    if (!stillConfigured || !Directory.Exists(existingPath))
                    {
                        DisposeWatcherLocked(existingPath);
                    }
                }

                // 2. Attach watchers for configured paths that just became online!
                foreach (var path in _configuredPeerPaths)
                {
                    if (!_watchersByPath.ContainsKey(path) && Directory.Exists(path))
                    {
                        if (TryAttachWatcherLocked(path))
                        {
                            newlyCameOnline = true;
                            Console.WriteLine($"[Watchdog] Offline folder came online: '{path}'");
                        }
                    }
                }

                onlineCount = _watchersByPath.Count;

                if (newlyCameOnline && onlineCount >= 2 && !_isSuppressed && Environment.TickCount64 >= _suppressedUntilTick)
                {
                    _pendingTriggerReason = WatchdogTriggerReason.OfflineFolderCameOnline;
                    _debounceTimer.Stop();
                    _debounceTimer.Interval = Math.Max(250, triggerDelayMs);
                    _debounceTimer.Start();
                    return true;
                }
            }

            return false;
        }

        public void SetSuppressed(bool suppressed)
        {
            lock (_lock)
            {
                _isSuppressed = suppressed;
                if (suppressed)
                {
                    _debounceTimer.Stop();
                    _pendingFiles.Clear();
                }
                else
                {
                    _suppressedUntilTick = Environment.TickCount64 + 1500;
                }
            }
        }

        /// <summary>
        /// Arms a delayed settle-and-retry check (e.g., when a sync skipped files that were still being copied).
        /// </summary>
        public void ArmRetryCheck(IEnumerable<string>? pendingPaths = null, int delayMs = 3500)
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (pendingPaths != null)
                {
                    foreach (var p in pendingPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && !_pendingFiles.ContainsKey(p))
                        {
                            _pendingFiles[p] = (-1, DateTime.MinValue);
                        }
                    }
                }
                _pendingTriggerReason = WatchdogTriggerReason.FileChanged;
                _debounceTimer.Stop();
                _debounceTimer.Interval = Math.Max(delayMs, _settlePollMs);
                _debounceTimer.Start();
            }
        }

        private void OnDebounceElapsed()
        {
            List<KeyValuePair<string, (long Size, DateTime LastWriteUtc)>> snapshot;
            WatchdogTriggerReason reason;

            lock (_lock)
            {
                if (_disposed || _isSuppressed)
                    return;

                long now = Environment.TickCount64;
                if (now < _suppressedUntilTick)
                {
                    // Timer fired slightly before post-sync echo cooldown ended — re-arm right after cooldown
                    // so user changes made at the exact moment a sync finishes are never dropped!
                    _debounceTimer.Stop();
                    _debounceTimer.Interval = Math.Max(150, (int)(_suppressedUntilTick - now) + 150);
                    _debounceTimer.Start();
                    return;
                }

                snapshot = _pendingFiles.ToList();
                reason = _pendingTriggerReason;
            }

            // Active-Write & Size-Stability Gate:
            // Never fire SyncTriggered while ANY recently touched file is still open for writing
            // (e.g. Windows Explorer / Resolve / Premiere copying a large clip) or still changing size/timestamp!
            bool stillBusy = false;
            var updatedSnapshots = new Dictionary<string, (long Size, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            var vanishedPaths = new List<string>();

            foreach (var kv in snapshot)
            {
                string path = kv.Key;
                if (!File.Exists(path))
                {
                    // File was deleted or moved away (or it was a directory) — no longer blocking
                    vanishedPaths.Add(path);
                    continue;
                }

                if (IsFileActivelyBeingWritten(path))
                {
                    stillBusy = true;
                    continue;
                }

                try
                {
                    var fi = new FileInfo(path);
                    var current = (fi.Length, fi.LastWriteTimeUtc);
                    if (kv.Value.Size < 0 || kv.Value.Size != current.Length || kv.Value.LastWriteUtc != current.LastWriteTimeUtc)
                    {
                        // Size or timestamp changed since last check (or first observation) -> wait one settle cycle!
                        updatedSnapshots[path] = current;
                        stillBusy = true;
                    }
                }
                catch (IOException)
                {
                    stillBusy = true;
                }
                catch
                {
                    // Ignore transient metadata errors on vanished files
                }
            }

            lock (_lock)
            {
                if (_disposed || _isSuppressed)
                    return;

                long nowAfter = Environment.TickCount64;
                if (nowAfter < _suppressedUntilTick)
                {
                    _debounceTimer.Stop();
                    _debounceTimer.Interval = Math.Max(150, (int)(_suppressedUntilTick - nowAfter) + 150);
                    _debounceTimer.Start();
                    return;
                }

                foreach (var v in vanishedPaths)
                    _pendingFiles.Remove(v);

                foreach (var u in updatedSnapshots)
                    _pendingFiles[u.Key] = u.Value;

                if (stillBusy)
                {
                    // Re-arm and keep waiting quietly until the copy finishes!
                    _debounceTimer.Stop();
                    _debounceTimer.Interval = _settlePollMs;
                    _debounceTimer.Start();
                    return;
                }

                // All pending files are closed and size/mtime-stable!
                _pendingFiles.Clear();
                _pendingTriggerReason = WatchdogTriggerReason.FileChanged;
            }

            SyncTriggered?.Invoke(ProfileId);
            SyncTriggeredWithReason?.Invoke(ProfileId, reason);
        }

        /// <summary>
        /// Probes whether another process (e.g. Windows Explorer, NLE, camera transfer) currently holds an open handle
        /// on the file. Requesting FileShare.None fails immediately with a sharing violation even when Explorer
        /// opens the destination with FileShare.Read!
        /// </summary>
        public static bool IsFileActivelyBeingWritten(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath)) return false;
                // Open with FileAccess.Read + FileShare.Read:
                // - Active writers (Explorer copy, NLE render, offload, ffmpeg) lack FileShare.Write here -> throws 0x80070020 (busy!)
                // - Read-only viewers (DaVinci Resolve, Premiere, BRAW Player) share FileShare.Read -> succeeds without starving auto-syncs!
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return false;
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) || ex.HResult == unchecked((int)0x80070021))
            {
                return true;
            }
            catch (IOException)
            {
                // Any other sharing/transient I/O error -> conservatively treat as busy
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryAttachWatcherLocked(string path)
        {
            try
            {
                var watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 64 * 1024
                };
                watcher.Created += OnFileSystemEvent;
                watcher.Changed += OnFileSystemEvent;
                watcher.Deleted += OnFileSystemEvent;
                watcher.Renamed += OnFileSystemEvent;
                watcher.Error += (_, _) =>
                {
                    // If drive is abruptly unplugged, FileSystemWatcher raises Error -> detach cleanly so reconnect re-triggers!
                    lock (_lock)
                    {
                        if (!_disposed && !Directory.Exists(path))
                        {
                            DisposeWatcherLocked(path);
                        }
                    }
                };
                watcher.EnableRaisingEvents = true;
                _watchersByPath[path] = watcher;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void DisposeWatcherLocked(string path)
        {
            if (_watchersByPath.TryGetValue(path, out var watcher))
            {
                _watchersByPath.Remove(path);
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch { }
            }
        }

        private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
        {
            if (_disposed || _isSuppressed)
                return;

            if (ShouldIgnoreEvent(e.FullPath, e.Name))
                return;

            lock (_lock)
            {
                if (_disposed || _isSuppressed) return;

                if (e is RenamedEventArgs renamed && !string.IsNullOrWhiteSpace(renamed.OldFullPath))
                {
                    _pendingFiles.Remove(renamed.OldFullPath);
                }

                // Track touched file path so OnDebounceElapsed can verify exclusive write completion & size stability
                if (e.ChangeType != WatcherChangeTypes.Deleted && !string.IsNullOrWhiteSpace(e.FullPath))
                {
                    if (File.Exists(e.FullPath))
                    {
                        try
                        {
                            var fi = new FileInfo(e.FullPath);
                            _pendingFiles[e.FullPath] = (fi.Length, fi.LastWriteTimeUtc);
                        }
                        catch
                        {
                            _pendingFiles[e.FullPath] = (-1, DateTime.MinValue);
                        }
                    }
                    else
                    {
                        // May be a newly created file whose metadata isn't visible yet; mark for probe
                        _pendingFiles[e.FullPath] = (-1, DateTime.MinValue);
                    }
                }
                else if (e.ChangeType == WatcherChangeTypes.Deleted && !string.IsNullOrWhiteSpace(e.FullPath))
                {
                    _pendingFiles.Remove(e.FullPath);
                }

                // If we are inside the short post-sync cooldown window, do NOT drop the event —
                // schedule the debounce check to fire right after cooldown expires so a file moved
                // at the exact moment a sync finishes is always caught!
                long now = Environment.TickCount64;
                int nextDelayMs = now < _suppressedUntilTick
                    ? Math.Max(_debounceMs, (int)(_suppressedUntilTick - now) + 250)
                    : _debounceMs;

                _debounceTimer.Stop();
                _debounceTimer.Interval = nextDelayMs;
                _debounceTimer.Start();
            }
        }

        private bool ShouldIgnoreEvent(string fullPath, string? relativeOrName)
        {
            string fileName = Path.GetFileName(fullPath);
            if (fileName.EndsWith(".pingpong-temp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".offload-temp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".cloud-temp", StringComparison.OrdinalIgnoreCase) ||
                fileName.Contains(".fr_proxy_tmp", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith(".fr_ro_probe_", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".filepart", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".pkf", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(relativeOrName))
            {
                var segments = relativeOrName.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var seg in segments)
                {
                    if (IgnoredSegments.Contains(seg)) return true;
                }
            }

            foreach (var pattern in _customIgnorePatterns)
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true))
                {
                    return true;
                }
            }

            return false;
        }

        private static List<string> NormalizePaths(IEnumerable<string> paths)
            => paths.Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => { try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)); } catch { return p.Trim(); } })
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _availabilityPollTimer.Stop();
                _availabilityPollTimer.Dispose();
                _debounceTimer.Stop();
                _debounceTimer.Dispose();

                foreach (var key in _watchersByPath.Keys.ToList())
                {
                    DisposeWatcherLocked(key);
                }
            }
        }
    }
}
