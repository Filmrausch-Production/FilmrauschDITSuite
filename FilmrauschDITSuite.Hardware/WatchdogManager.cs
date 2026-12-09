using System;
using System.Collections.Generic;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Hardware
{
    public class WatchdogManager : IDisposable
    {
        private readonly Dictionary<string, ProfileWatchdog> _activeWatchdogs = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();

        public event Action<string>? OnAutoSyncTriggered;

        /// <summary>
        /// Toggles monitoring for a SyncProfile keyed by its immutable SyncID.
        /// Returns true if the watchdog is now active, or false if turned off / source unavailable.
        /// </summary>
        public bool ToggleWatchdog(SyncProfile profile, IEnumerable<string>? ignorePatterns = null)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.SyncID))
                return false;

            lock (_lock)
            {
                if (_activeWatchdogs.TryGetValue(profile.SyncID, out var existing))
                {
                    existing.Dispose();
                    _activeWatchdogs.Remove(profile.SyncID);
                    Console.WriteLine($"[Watchdog] OFF for '{profile.Name}'");
                    return false;
                }

                var watchdog = new ProfileWatchdog(profile.SyncID, profile.SourceFolder, ignorePatterns);
                if (!watchdog.IsHealthy)
                {
                    watchdog.Dispose();
                    Console.WriteLine($"[Watchdog] Cannot start for '{profile.Name}': Source folder '{profile.SourceFolder}' is offline or does not exist.");
                    return false;
                }

                watchdog.SyncTriggered += id => OnAutoSyncTriggered?.Invoke(id);
                _activeWatchdogs[profile.SyncID] = watchdog;
                Console.WriteLine($"[Watchdog] ON for '{profile.Name}' ({profile.SourceFolder})");
                return true;
            }
        }

        // Backwards-compatible overload for TestRunner
        public void ToggleWatchdog(string profileKey, string sideA, string sideB)
        {
            lock (_lock)
            {
                if (_activeWatchdogs.TryGetValue(profileKey, out var existing))
                {
                    existing.Dispose();
                    _activeWatchdogs.Remove(profileKey);
                }
                else
                {
                    var watchdog = new ProfileWatchdog(profileKey, sideA);
                    watchdog.SyncTriggered += id => OnAutoSyncTriggered?.Invoke(id);
                    _activeWatchdogs[profileKey] = watchdog;
                }
            }
        }

        public void StopWatchdog(string profileKey)
        {
            lock (_lock)
            {
                if (_activeWatchdogs.TryGetValue(profileKey, out var existing))
                {
                    existing.Dispose();
                    _activeWatchdogs.Remove(profileKey);
                }
            }
        }

        public bool IsWatching(string profileKey)
        {
            lock (_lock)
            {
                return _activeWatchdogs.ContainsKey(profileKey);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                foreach (var wd in _activeWatchdogs.Values)
                {
                    wd.Dispose();
                }
                _activeWatchdogs.Clear();
            }
        }
    }
}
