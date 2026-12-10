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
        private readonly System.Timers.Timer _debounceTimer;
        private readonly System.Timers.Timer _availabilityPollTimer;
        private readonly object _lock = new();
        private readonly string[] _customIgnorePatterns;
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

        public ProfileWatchdog(string profileId, IEnumerable<string> peerPaths, IEnumerable<string>? customIgnorePatterns = null)
        {
            ProfileId = profileId;
            _customIgnorePatterns = customIgnorePatterns?.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray() ?? Array.Empty<string>();
            _configuredPeerPaths = NormalizePaths(peerPaths);

            _debounceTimer = new System.Timers.Timer(5000) { AutoReset = false };
            _debounceTimer.Elapsed += (_, _) =>
            {
                WatchdogTriggerReason reason;
                lock (_lock)
                {
                    if (_disposed || _isSuppressed || Environment.TickCount64 < _suppressedUntilTick)
                        return;
                    reason = _pendingTriggerReason;
                    _pendingTriggerReason = WatchdogTriggerReason.FileChanged;
                }

                SyncTriggered?.Invoke(ProfileId);
                SyncTriggeredWithReason?.Invoke(ProfileId, reason);
            };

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
                }
                else
                {
                    _suppressedUntilTick = Environment.TickCount64 + 2500;
                }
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
            if (_disposed || _isSuppressed || Environment.TickCount64 < _suppressedUntilTick)
                return;

            if (ShouldIgnoreEvent(e.FullPath, e.Name))
                return;

            lock (_lock)
            {
                if (_disposed || _isSuppressed) return;
                _debounceTimer.Stop();
                _debounceTimer.Interval = 5000;
                _debounceTimer.Start();
            }
        }

        private bool ShouldIgnoreEvent(string fullPath, string? relativeOrName)
        {
            string fileName = Path.GetFileName(fullPath);
            if (fileName.EndsWith(".pingpong-temp", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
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
