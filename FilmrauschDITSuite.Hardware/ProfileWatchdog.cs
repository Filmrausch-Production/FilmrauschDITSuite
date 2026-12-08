using System;
using System.IO;

namespace FilmrauschDITSuite.Hardware
{
    public class ProfileWatchdog : IDisposable
    {
        private readonly FileSystemWatcher? _watcherA;
        private readonly FileSystemWatcher? _watcherB;
        private readonly System.Timers.Timer _debounceTimer;

        public string ProfileName { get; }

        // This event fires when the 5-second cooldown completes
        public event Action<string>? SyncTriggered;

        public ProfileWatchdog(string profileName, string sideA, string sideB)
        {
            ProfileName = profileName;

            // Initialize the 5-second settling delay explicitly using System.Timers
            _debounceTimer = new System.Timers.Timer(5000);
            _debounceTimer.AutoReset = false;
            _debounceTimer.Elapsed += (s, e) => SyncTriggered?.Invoke(ProfileName);

            try
            {
                if (Directory.Exists(sideA))
                {
                    _watcherA = new FileSystemWatcher(sideA) { IncludeSubdirectories = true };
                    AttachEvents(_watcherA);
                    _watcherA.EnableRaisingEvents = true;
                }

                if (Directory.Exists(sideB))
                {
                    _watcherB = new FileSystemWatcher(sideB) { IncludeSubdirectories = true };
                    AttachEvents(_watcherB);
                    _watcherB.EnableRaisingEvents = true;
                }
            }
            catch
            {
                // Fails safely if the directory is locked or offline
            }
        }

        private void AttachEvents(FileSystemWatcher watcher)
        {
            // Detect creation, modification, deletion, or renaming
            watcher.Created += OnFileSystemEvent;
            watcher.Changed += OnFileSystemEvent;
            watcher.Deleted += OnFileSystemEvent;
            watcher.Renamed += OnFileSystemEvent;
        }

        private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
        {
            // Reset the 5-second timer on every file change
            _debounceTimer.Stop();
            _debounceTimer.Start();
        }

        public void Dispose()
        {
            // Clean up when the user turns the watchdog off
            _debounceTimer.Dispose();
            if (_watcherA != null)
            {
                _watcherA.EnableRaisingEvents = false;
                _watcherA.Dispose();
            }
            if (_watcherB != null)
            {
                _watcherB.EnableRaisingEvents = false;
                _watcherB.Dispose();
            }
        }
    }
}