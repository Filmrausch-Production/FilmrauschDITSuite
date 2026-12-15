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
        public event Action<string, WatchdogTriggerReason>? OnAutoSyncTriggeredWithReason;

        public bool ToggleWatchdog(SyncProfile profile, IEnumerable<string>? ignorePatterns = null)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.SyncID))
                return false;

            profile.EnsurePeersMigrated();

            lock (_lock)
            {
                if (_activeWatchdogs.TryGetValue(profile.SyncID, out var existing))
                {
                    existing.Dispose();
                    _activeWatchdogs.Remove(profile.SyncID);
                    Console.WriteLine($"[Watchdog] OFF for '{profile.Name}'");
                    return false;
                }

                var watchdog = new ProfileWatchdog(profile.SyncID, profile.PeerFolders, ignorePatterns);
                if (!watchdog.IsHealthy)
                {
                    watchdog.Dispose();
                    Console.WriteLine($"[Watchdog] Cannot start for '{profile.Name}': No online peer folders found.");
                    return false;
                }

                watchdog.SyncTriggered += id => OnAutoSyncTriggered?.Invoke(id);
                watchdog.SyncTriggeredWithReason += (id, reason) => OnAutoSyncTriggeredWithReason?.Invoke(id, reason);
                _activeWatchdogs[profile.SyncID] = watchdog;
                Console.WriteLine($"[Watchdog] ON for '{profile.Name}' ({watchdog.MonitoredPaths.Count}/{profile.PeerFolders.Count} online folders)");
                return true;
            }
        }

        /// <summary>
        /// Refreshes all active Watchdogs with the latest (possibly serial-remapped) peer folder paths.
        /// Any Watchdog whose previously offline folder just came online will automatically trigger a sync check.
        /// </summary>
        public int RefreshMonitoredPeers(IEnumerable<SyncProfile> profiles)
        {
            int triggered = 0;
            lock (_lock)
            {
                foreach (var profile in profiles)
                {
                    if (_activeWatchdogs.TryGetValue(profile.SyncID, out var watchdog))
                    {
                        if (watchdog.RefreshPeerAvailability(profile.PeerFolders))
                        {
                            triggered++;
                        }
                    }
                }
            }
            return triggered;
        }

        public void SetSyncSuppression(string? profileId, bool suppressed)
        {
            if (string.IsNullOrWhiteSpace(profileId)) return;
            lock (_lock)
            {
                if (_activeWatchdogs.TryGetValue(profileId, out var wd))
                {
                    wd.SetSuppressed(suppressed);
                }
            }
        }

        public void ArmRetryCheck(string? profileId, IEnumerable<string>? pendingPaths = null, int delayMs = 3500)
        {
            if (string.IsNullOrWhiteSpace(profileId)) return;
            lock (_lock)
            {
                if (_activeWatchdogs.TryGetValue(profileId, out var wd))
                {
                    wd.ArmRetryCheck(pendingPaths, delayMs);
                }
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
                    var watchdog = new ProfileWatchdog(profileKey, sideA, sideB);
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
