using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Engine
{
    public class StateManager
    {
        private static readonly JsonSerializerOptions WriteIndentedOptions = new() { WriteIndented = true };
        private readonly string _dataDirectory;
        private readonly object _ioLock = new();
        private AppSettings? _cachedSettings;

        public StateManager()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _dataDirectory = Path.GetFullPath(Path.Combine(localAppData, "FilmrauschDITSuite"));

            if (!Directory.Exists(_dataDirectory))
            {
                Directory.CreateDirectory(_dataDirectory);
            }
        }

        private string ResolveSafeFilePath(string fileName)
        {
            string safeName = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                throw new ArgumentException("Invalid state file name.", nameof(fileName));
            }

            string fullPath = Path.GetFullPath(Path.Combine(_dataDirectory, safeName));
            string rootWithSep = _dataDirectory.EndsWith(Path.DirectorySeparatorChar)
                ? _dataDirectory
                : _dataDirectory + Path.DirectorySeparatorChar;

            if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("State path traversal blocked.");
            }

            return fullPath;
        }

        private static string SanitizeIdentifier(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "default";
            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(id.Where(ch => !invalid.Contains(ch) && ch != '.' && ch != '/' && ch != '\\').ToArray());
            return string.IsNullOrWhiteSpace(cleaned) ? "default" : cleaned;
        }

        // Atomic, thread-safe JSON write via temp file + rename
        private void SaveJson<T>(string fileName, T data)
        {
            string targetPath = ResolveSafeFilePath(fileName);
            string tempPath = targetPath + ".tmp";
            var json = JsonSerializer.Serialize(data, WriteIndentedOptions);

            lock (_ioLock)
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, targetPath, overwrite: true);
            }
        }

        // Fault-tolerant, thread-safe JSON load
        private T? LoadJson<T>(string fileName)
        {
            string filePath = ResolveSafeFilePath(fileName);

            lock (_ioLock)
            {
                if (!File.Exists(filePath)) return default;

                try
                {
                    var json = File.ReadAllText(filePath);
                    return JsonSerializer.Deserialize<T>(json);
                }
                catch (JsonException)
                {
                    // Preserve corrupted state file for inspection rather than crashing startup
                    try
                    {
                        string backupPath = $"{filePath}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
                        File.Move(filePath, backupPath, overwrite: true);
                    }
                    catch { }
                    return default;
                }
            }
        }

        // --- SPECIFIC API CALLS ---

        public void SaveVolumes(List<VolumeEntity> volumes) => SaveJson("PingPong_Volumes.json", volumes);
        public List<VolumeEntity> LoadVolumes() => LoadJson<List<VolumeEntity>>("PingPong_Volumes.json") ?? new List<VolumeEntity>();

        public void SaveSettings(AppSettings settings)
        {
            SaveJson("PingPong_Settings.json", settings);
            lock (_ioLock) _cachedSettings = settings;
        }

        public AppSettings LoadSettings()
        {
            lock (_ioLock)
            {
                if (_cachedSettings != null) return _cachedSettings;
            }
            var loaded = LoadJson<AppSettings>("PingPong_Settings.json") ?? new AppSettings();
            lock (_ioLock) _cachedSettings = loaded;
            return loaded;
        }

        public void SaveProfiles(List<SyncJob> profiles) => SaveJson("PingPong_Profiles.json", profiles);
        public List<SyncJob> LoadProfiles() => LoadJson<List<SyncJob>>("PingPong_Profiles.json") ?? new List<SyncJob>();

        public void SaveFolderState(string folderId, Dictionary<string, FileStateEntity> state)
            => SaveJson($"State_{SanitizeIdentifier(folderId)}.json", state);

        public Dictionary<string, FileStateEntity> LoadFolderState(string folderId)
            => LoadJson<Dictionary<string, FileStateEntity>>($"State_{SanitizeIdentifier(folderId)}.json") ?? new Dictionary<string, FileStateEntity>();

        // --- PER-PROFILE DELETION TOMBSTONES (PREVENT OFFLINE SHUTTLE RESURRECTION) ---
        public void SaveDeletionTombstones(string profileId, Dictionary<string, DateTime> tombstones)
            => SaveJson($"Tombstones_{SanitizeIdentifier(profileId)}.json", tombstones);

        public Dictionary<string, DateTime> LoadDeletionTombstones(string profileId)
            => LoadJson<Dictionary<string, DateTime>>($"Tombstones_{SanitizeIdentifier(profileId)}.json")
               ?? new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        // --- SYNC PROFILES ---
        public void SaveSyncProfiles(List<SyncProfile> profiles) => SaveJson("SyncProfiles.json", profiles);
        public List<SyncProfile> LoadSyncProfiles() => LoadJson<List<SyncProfile>>("SyncProfiles.json") ?? new List<SyncProfile>();

        // --- DIT PROJECTS ---
        public void SaveProjects(List<DitProject> projects) => SaveJson("Projects.json", projects);
        public List<DitProject> LoadProjects() => LoadJson<List<DitProject>>("Projects.json") ?? new List<DitProject>();

        // --- OFFLOAD PRESETS ---
        public void SaveOffloadPresets(List<OffloadPreset> presets) => SaveJson("OffloadPresets.json", presets);
        public List<OffloadPreset> LoadOffloadPresets() => LoadJson<List<OffloadPreset>>("OffloadPresets.json") ?? new List<OffloadPreset>();

        // --- CLOUD DELIVERY TARGETS & PERSISTENT UPLOAD QUEUE ---
        public void SaveCloudTargets(List<CloudDeliveryTarget> targets) => SaveJson("CloudTargets.json", targets);
        public List<CloudDeliveryTarget> LoadCloudTargets() => LoadJson<List<CloudDeliveryTarget>>("CloudTargets.json") ?? new List<CloudDeliveryTarget>();

        public void SaveCloudQueue(List<CloudUploadItem> items) => SaveJson("CloudQueue.json", items);
        public List<CloudUploadItem> LoadCloudQueue() => LoadJson<List<CloudUploadItem>>("CloudQueue.json") ?? new List<CloudUploadItem>();

        // --- PROXY GENERATOR WATCH FOLDERS ---
        public void SaveProxyWatchFolders(List<ProxyWatchFolder> folders) => SaveJson("ProxyWatchFolders.json", folders);
        public List<ProxyWatchFolder> LoadProxyWatchFolders() => LoadJson<List<ProxyWatchFolder>>("ProxyWatchFolders.json") ?? new List<ProxyWatchFolder>();

        // --- PERSISTENT TRANSFER HISTORY LEDGER (FOR REPORTS & DAILY PDF EXPORTS) ---
        private string GetHistoryDirectory()
        {
            string dir = Path.Combine(_dataDirectory, "History");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }

        public void SaveTransferRecord(TransferRecord record)
        {
            if (record == null || string.IsNullOrWhiteSpace(record.RecordId)) return;
            string dir = GetHistoryDirectory();
            string stamp = record.StartedUtc.ToString("yyyyMMdd_HHmmss");
            string fileName = $"{stamp}_{SanitizeIdentifier(record.RecordId)}.json";
            string targetPath = Path.GetFullPath(Path.Combine(dir, fileName));
            string tempPath = targetPath + ".tmp";

            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(record, options);

            lock (_ioLock)
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, targetPath, overwrite: true);
            }
        }

        public List<TransferRecord> LoadTransferRecords(string? projectId = null)
        {
            string dir = GetHistoryDirectory();
            var records = new List<TransferRecord>();

            lock (_ioLock)
            {
                if (!Directory.Exists(dir)) return records;
                foreach (var file in Directory.GetFiles(dir, "*.json"))
                {
                    try
                    {
                        var rec = JsonSerializer.Deserialize<TransferRecord>(File.ReadAllText(file));
                        if (rec == null) continue;
                        if (projectId == null || string.Equals(rec.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                        {
                            records.Add(rec);
                        }
                    }
                    catch { }
                }
            }

            return records.OrderByDescending(r => r.StartedUtc).ToList();
        }

        public bool DeleteTransferRecord(string recordId)
        {
            if (string.IsNullOrWhiteSpace(recordId)) return false;
            string dir = GetHistoryDirectory();
            string safeId = SanitizeIdentifier(recordId);

            lock (_ioLock)
            {
                foreach (var file in Directory.GetFiles(dir, $"*_{safeId}.json"))
                {
                    try { File.Delete(file); return true; } catch { }
                }
            }
            return false;
        }
    }
}
