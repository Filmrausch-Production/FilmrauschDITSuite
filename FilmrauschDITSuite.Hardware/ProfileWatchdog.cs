using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;

namespace FilmrauschDITSuite.Hardware
{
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

        private readonly List<FileSystemWatcher> _watchers = new();
        private readonly System.Timers.Timer _debounceTimer;
        private readonly object _timerLock = new();
        private readonly string[] _customIgnorePatterns;
        private bool _disposed;
        private long _suppressedUntilTick;
        private volatile bool _isSuppressed;

        public string ProfileId { get; }
        public IReadOnlyList<string> MonitoredPaths { get; }
        public bool IsHealthy => _watchers.Count > 0;

        public event Action<string>? SyncTriggered;

        public ProfileWatchdog(string profileId, IEnumerable<string> peerPaths, IEnumerable<string>? customIgnorePatterns = null)
        {
            ProfileId = profileId;
            _customIgnorePatterns = customIgnorePatterns?.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray() ?? Array.Empty<string>();

            _debounceTimer = new System.Timers.Timer(5000) { AutoReset = false };
            _debounceTimer.Elapsed += (_, _) =>
            {
                if (!_disposed && !_isSuppressed && Environment.TickCount64 >= _suppressedUntilTick)
                {
                    SyncTriggered?.Invoke(ProfileId);
                }
            };

            var onlineList = new List<string>();
            foreach (var path in peerPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        var watcher = new FileSystemWatcher(path)
                        {
                            IncludeSubdirectories = true,
                            InternalBufferSize = 64 * 1024
                        };
                        AttachEvents(watcher);
                        watcher.EnableRaisingEvents = true;
                        _watchers.Add(watcher);
                        onlineList.Add(path);
                    }
                }
                catch
                {
                    // Skip offline or inaccessible peer
                }
            }

            MonitoredPaths = onlineList;
        }

        public ProfileWatchdog(string profileId, string sourcePath, IEnumerable<string>? customIgnorePatterns = null)
            : this(profileId, new[] { sourcePath }, customIgnorePatterns)
        {
        }

        public ProfileWatchdog(string profileName, string sideA, string sideB)
            : this(profileName, new[] { sideA, sideB }, null)
        {
        }

        public void SetSuppressed(bool suppressed)
        {
            lock (_timerLock)
            {
                _isSuppressed = suppressed;
                if (suppressed)
                {
                    _debounceTimer.Stop();
                }
                else
                {
                    // Ignore trailing OS timestamp/flush events for 2.5s right after our own sync completes
                    _suppressedUntilTick = Environment.TickCount64 + 2500;
                }
            }
        }

        private void AttachEvents(FileSystemWatcher watcher)
        {
            watcher.Created += OnFileSystemEvent;
            watcher.Changed += OnFileSystemEvent;
            watcher.Deleted += OnFileSystemEvent;
            watcher.Renamed += OnFileSystemEvent;
        }

        private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
        {
            if (_disposed || _isSuppressed || Environment.TickCount64 < _suppressedUntilTick)
                return;

            if (ShouldIgnoreEvent(e.FullPath, e.Name))
                return;

            lock (_timerLock)
            {
                if (_disposed || _isSuppressed) return;
                _debounceTimer.Stop();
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

        public void Dispose()
        {
            lock (_timerLock)
            {
                if (_disposed) return;
                _disposed = true;
                _debounceTimer.Stop();
                _debounceTimer.Dispose();
            }

            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch { }
            }
            _watchers.Clear();
        }
    }
}
