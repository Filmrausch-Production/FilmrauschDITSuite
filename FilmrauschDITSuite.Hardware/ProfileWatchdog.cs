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

        private readonly FileSystemWatcher? _sourceWatcher;
        private readonly System.Timers.Timer _debounceTimer;
        private readonly object _timerLock = new();
        private readonly string[] _customIgnorePatterns;
        private bool _disposed;

        public string ProfileId { get; }
        public string SourcePath { get; }
        public bool IsHealthy { get; }

        // Fires once file system writes settle for 5 continuous seconds
        public event Action<string>? SyncTriggered;

        public ProfileWatchdog(string profileId, string sourcePath, IEnumerable<string>? customIgnorePatterns = null)
        {
            ProfileId = profileId;
            SourcePath = sourcePath;
            _customIgnorePatterns = customIgnorePatterns?.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray() ?? Array.Empty<string>();

            _debounceTimer = new System.Timers.Timer(5000) { AutoReset = false };
            _debounceTimer.Elapsed += (_, _) =>
            {
                if (!_disposed)
                {
                    SyncTriggered?.Invoke(ProfileId);
                }
            };

            try
            {
                if (!string.IsNullOrWhiteSpace(sourcePath) && Directory.Exists(sourcePath))
                {
                    // Watch ONLY the Source directory so our own sync writes & MHL generation
                    // on Destination targets never create a self-triggering infinite loop!
                    _sourceWatcher = new FileSystemWatcher(sourcePath)
                    {
                        IncludeSubdirectories = true,
                        InternalBufferSize = 64 * 1024 // 64KB buffer prevents event drops during burst camera writes
                    };
                    AttachEvents(_sourceWatcher);
                    _sourceWatcher.EnableRaisingEvents = true;
                    IsHealthy = true;
                }
            }
            catch
            {
                IsHealthy = false;
            }
        }

        // Backwards-compatible constructor for existing callers / TestRunner
        public ProfileWatchdog(string profileName, string sideA, string sideB)
            : this(profileName, sideA, (IEnumerable<string>?)null)
        {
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
            if (_disposed || ShouldIgnoreEvent(e.FullPath, e.Name))
                return;

            lock (_timerLock)
            {
                if (_disposed) return;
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

            if (_sourceWatcher != null)
            {
                _sourceWatcher.EnableRaisingEvents = false;
                _sourceWatcher.Dispose();
            }
        }
    }
}
