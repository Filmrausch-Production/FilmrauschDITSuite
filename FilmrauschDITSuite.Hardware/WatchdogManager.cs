using System;
using System.Collections.Generic;

namespace FilmrauschDITSuite.Hardware
{
    public class WatchdogManager
    {
        private readonly Dictionary<string, ProfileWatchdog> _activeWatchdogs = new();

        // The Pipeline Manager will listen to this event
        public event Action<string>? OnAutoSyncTriggered;

        public void ToggleWatchdog(string profileName, string sideA, string sideB)
        {
            if (_activeWatchdogs.ContainsKey(profileName))
            {
                // Turn off
                _activeWatchdogs[profileName].Dispose();
                _activeWatchdogs.Remove(profileName);
                Console.WriteLine($"[Watchdog] OFF for '{profileName}'");
            }
            else
            {
                // Turn on
                var watchdog = new ProfileWatchdog(profileName, sideA, sideB);
                watchdog.SyncTriggered += (name) => OnAutoSyncTriggered?.Invoke(name);
                _activeWatchdogs[profileName] = watchdog;
                Console.WriteLine($"[Watchdog] ON for '{profileName}'. Monitoring drives...");
            }
        }

        public bool IsWatching(string profileName) => _activeWatchdogs.ContainsKey(profileName);
    }
}