using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Security;
using FilmrauschDITSuite.Core.Sharing;

namespace FilmrauschDITSuite.Core.Engine
{
    public class StateManager
    {
        private static readonly JsonSerializerOptions WriteIndentedOptions = new() { WriteIndented = true };
        private static readonly object SharedIoLock = new();
        private static AppSettings? _sharedCachedSettings;
        private readonly string _dataDirectory;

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

        // Atomic, durable, thread-safe JSON write via unique temp file + Flush(flushToDisk: true) + rename
        private void SaveJson<T>(string fileName, T data)
        {
            string targetPath = ResolveSafeFilePath(fileName);
            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            byte[] utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(data, WriteIndentedOptions);

            lock (SharedIoLock)
            {
                try
                {
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(utf8Bytes, 0, utf8Bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }
                    File.Move(tempPath, targetPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { }
                    }
                }
            }
        }

        // Fault-tolerant, thread-safe JSON load
        private T? LoadJson<T>(string fileName)
        {
            string filePath = ResolveSafeFilePath(fileName);

            lock (SharedIoLock)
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
            string plainSecret = DpapiSecretProtector.Unprotect(settings.GoogleOAuthClientSecret);
            string originalProp = settings.GoogleOAuthClientSecret;
            try
            {
                if (!string.IsNullOrEmpty(plainSecret))
                {
                    settings.GoogleOAuthClientSecret = DpapiSecretProtector.Protect(plainSecret);
                }
                SaveJson("PingPong_Settings.json", settings);
            }
            finally
            {
                settings.GoogleOAuthClientSecret = plainSecret;
            }
            lock (SharedIoLock) _sharedCachedSettings = settings;
        }

        public AppSettings LoadSettings()
        {
            lock (SharedIoLock)
            {
                if (_sharedCachedSettings != null) return _sharedCachedSettings;
            }
            var loaded = LoadJson<AppSettings>("PingPong_Settings.json") ?? new AppSettings();
            if (!string.IsNullOrEmpty(loaded.GoogleOAuthClientSecret))
            {
                bool needsMigration = !DpapiSecretProtector.IsProtected(loaded.GoogleOAuthClientSecret) && OperatingSystem.IsWindows();
                loaded.GoogleOAuthClientSecret = DpapiSecretProtector.Unprotect(loaded.GoogleOAuthClientSecret);
                if (needsMigration && !string.IsNullOrEmpty(loaded.GoogleOAuthClientSecret))
                {
                    try { SaveSettings(loaded); } catch { }
                }
            }
            lock (SharedIoLock) _sharedCachedSettings = loaded;
            return loaded;
        }

        public void SaveProfiles(List<SyncJob> profiles) => SaveJson("PingPong_Profiles.json", profiles);
        public List<SyncJob> LoadProfiles() => LoadJson<List<SyncJob>>("PingPong_Profiles.json") ?? new List<SyncJob>();

        public void SaveFolderState(string folderId, Dictionary<string, FileStateEntity> state)
            => SaveJson($"State_{SanitizeIdentifier(folderId)}.json", state);

        public Dictionary<string, FileStateEntity> LoadFolderState(string folderId)
        {
            var raw = LoadJson<Dictionary<string, FileStateEntity>>($"State_{SanitizeIdentifier(folderId)}.json");
            return raw != null
                ? new Dictionary<string, FileStateEntity>(raw, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, FileStateEntity>(StringComparer.OrdinalIgnoreCase);
        }

        // --- PER-PROFILE DELETION TOMBSTONES (PREVENT OFFLINE SHUTTLE RESURRECTION) ---
        public void SaveDeletionTombstones(string profileId, Dictionary<string, DateTime> tombstones)
            => SaveJson($"Tombstones_{SanitizeIdentifier(profileId)}.json", tombstones);

        public Dictionary<string, DateTime> LoadDeletionTombstones(string profileId)
        {
            var raw = LoadJson<Dictionary<string, DateTime>>($"Tombstones_{SanitizeIdentifier(profileId)}.json");
            return raw != null
                ? new Dictionary<string, DateTime>(raw, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }

        // --- SYNC PROFILES ---
        public void SaveSyncProfiles(List<SyncProfile> profiles) => SaveJson("SyncProfiles.json", profiles);
        public List<SyncProfile> LoadSyncProfiles() => LoadJson<List<SyncProfile>>("SyncProfiles.json") ?? new List<SyncProfile>();

        // --- DIT PROJECTS ---
        public void SaveProjects(List<DitProject> projects) => SaveJson("Projects.json", projects);
        public List<DitProject> LoadProjects()
        {
            var projects = LoadJson<List<DitProject>>("Projects.json") ?? new List<DitProject>();
            foreach (var p in projects) p.EnsureV12Migrated();
            return projects;
        }

        // --- OFFLOAD PRESETS ---
        public void SaveOffloadPresets(List<OffloadPreset> presets) => SaveJson("OffloadPresets.json", presets);
        public List<OffloadPreset> LoadOffloadPresets() => LoadJson<List<OffloadPreset>>("OffloadPresets.json") ?? new List<OffloadPreset>();

        // --- CLOUD DELIVERY TARGETS & PERSISTENT UPLOAD QUEUE ---
        public void SaveCloudTargets(List<CloudDeliveryTarget> targets)
        {
            var plainSecrets = new string[targets.Count];
            for (int i = 0; i < targets.Count; i++)
            {
                plainSecrets[i] = DpapiSecretProtector.Unprotect(targets[i].S3SecretAccessKey);
            }

            try
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    if (!string.IsNullOrEmpty(plainSecrets[i]))
                        targets[i].S3SecretAccessKey = DpapiSecretProtector.Protect(plainSecrets[i]);
                }
                SaveJson("CloudTargets.json", targets);
            }
            finally
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    targets[i].S3SecretAccessKey = plainSecrets[i];
                }
            }
        }

        public List<CloudDeliveryTarget> LoadCloudTargets()
        {
            var targets = LoadJson<List<CloudDeliveryTarget>>("CloudTargets.json") ?? new List<CloudDeliveryTarget>();
            bool migratedAny = false;
            foreach (var t in targets)
            {
                if (!string.IsNullOrEmpty(t.S3SecretAccessKey))
                {
                    if (!DpapiSecretProtector.IsProtected(t.S3SecretAccessKey) && OperatingSystem.IsWindows())
                        migratedAny = true;
                    t.S3SecretAccessKey = DpapiSecretProtector.Unprotect(t.S3SecretAccessKey);
                }
            }
            if (migratedAny)
            {
                try { SaveCloudTargets(targets); } catch { }
            }
            return targets;
        }

        public void SaveCloudQueue(List<CloudUploadItem> items) => SaveJson("CloudQueue.json", items);
        public List<CloudUploadItem> LoadCloudQueue() => LoadJson<List<CloudUploadItem>>("CloudQueue.json") ?? new List<CloudUploadItem>();

        // --- PROXY GENERATOR WATCH FOLDERS & PERSISTENT QUEUE ---
        public void SaveProxyWatchFolders(List<ProxyWatchFolder> folders) => SaveJson("ProxyWatchFolders.json", folders);
        public List<ProxyWatchFolder> LoadProxyWatchFolders() => LoadJson<List<ProxyWatchFolder>>("ProxyWatchFolders.json") ?? new List<ProxyWatchFolder>();

        public void SaveProxyQueue(List<ProxyJobItem> jobs) => SaveJson("ProxyJobQueue.json", jobs);
        public List<ProxyJobItem> LoadProxyQueue() => LoadJson<List<ProxyJobItem>>("ProxyJobQueue.json") ?? new List<ProxyJobItem>();

        // --- LOCAL-ONLY BACKUP SLOT MAPPINGS (Spec D7: NEVER stored in DitProject, NEVER synced!) ---
        public void SaveLocalSlotMappings(Dictionary<string, LocalSlotMapping> mappings)
            => SaveJson("local_slot_mappings.json", mappings ?? new Dictionary<string, LocalSlotMapping>(StringComparer.OrdinalIgnoreCase));

        public Dictionary<string, LocalSlotMapping> LoadLocalSlotMappings()
            => LoadJson<Dictionary<string, LocalSlotMapping>>("local_slot_mappings.json")
               ?? new Dictionary<string, LocalSlotMapping>(StringComparer.OrdinalIgnoreCase);

        public static string BuildSlotMappingKey(string projectId, string slotId) => $"{projectId}:{slotId}";

        // --- PERSISTED OFFLOAD END-OF-TRANSFER VERIFICATION CHECKPOINTS (Spec B1) ---
        private string GetOffloadVerifyDir()
        {
            string dir = Path.Combine(_dataDirectory, "OffloadVerifyState");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }

        public void SaveOffloadVerifyCheckpoint(OffloadVerifyCheckpoint checkpoint)
        {
            if (checkpoint == null || string.IsNullOrWhiteSpace(checkpoint.JobId)) return;
            checkpoint.UpdatedUtc = DateTime.UtcNow;
            string dir = GetOffloadVerifyDir();
            string target = Path.Combine(dir, $"{SanitizeIdentifier(checkpoint.JobId)}.json");
            string temp = $"{target}.{Guid.NewGuid():N}.tmp";
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(checkpoint, WriteIndentedOptions);
            lock (SharedIoLock)
            {
                try
                {
                    using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(utf8, 0, utf8.Length);
                        fs.Flush(flushToDisk: true);
                    }
                    File.Move(temp, target, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temp)) { try { File.Delete(temp); } catch { } }
                }
            }
        }

        public OffloadVerifyCheckpoint? LoadOffloadVerifyCheckpoint(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId)) return null;
            string target = Path.Combine(GetOffloadVerifyDir(), $"{SanitizeIdentifier(jobId)}.json");
            lock (SharedIoLock)
            {
                if (!File.Exists(target)) return null;
                try { return JsonSerializer.Deserialize<OffloadVerifyCheckpoint>(File.ReadAllText(target)); }
                catch { return null; }
            }
        }

        public List<OffloadVerifyCheckpoint> LoadAllOffloadVerifyCheckpoints()
        {
            var list = new List<OffloadVerifyCheckpoint>();
            string dir = GetOffloadVerifyDir();
            lock (SharedIoLock)
            {
                if (!Directory.Exists(dir)) return list;
                foreach (var file in Directory.GetFiles(dir, "*.json"))
                {
                    try
                    {
                        var cp = JsonSerializer.Deserialize<OffloadVerifyCheckpoint>(File.ReadAllText(file));
                        if (cp != null) list.Add(cp);
                    }
                    catch { }
                }
            }
            return list;
        }

        public void DeleteOffloadVerifyCheckpoint(string jobId)
        {
            if (string.IsNullOrWhiteSpace(jobId)) return;
            string target = Path.Combine(GetOffloadVerifyDir(), $"{SanitizeIdentifier(jobId)}.json");
            lock (SharedIoLock)
            {
                if (File.Exists(target)) { try { File.Delete(target); } catch { } }
            }
        }

        // --- DEVICE IDENTITY (Ed25519) & E2E SHARE KEYS (DPAPI-PROTECTED) ---
        public DeviceIdentity LoadOrCreateDeviceIdentity()
        {
            var existing = LoadJson<DeviceIdentity>("device_identity.json");
            if (existing != null && !string.IsNullOrWhiteSpace(existing.DeviceId) && !string.IsNullOrWhiteSpace(existing.PublicKeyBase64Url))
                return existing;

            var created = ProjectShareCrypto.CreateNewDeviceIdentity();
            SaveJson("device_identity.json", created);
            return created;
        }

        public void SaveDeviceIdentity(DeviceIdentity identity) => SaveJson("device_identity.json", identity);

        public void SaveShareProjectKey(string shareId, byte[] key32)
        {
            if (string.IsNullOrWhiteSpace(shareId) || key32 == null || key32.Length != 32) return;
            var map = LoadJson<Dictionary<string, string>>("share_keys.json") ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            map[shareId] = DpapiSecretProtector.Protect(ProjectShareCrypto.Base64UrlEncode(key32));
            SaveJson("share_keys.json", map);
        }

        public byte[]? LoadShareProjectKey(string shareId)
        {
            if (string.IsNullOrWhiteSpace(shareId)) return null;
            var map = LoadJson<Dictionary<string, string>>("share_keys.json");
            if (map == null || !map.TryGetValue(shareId, out var protectedKey)) return null;
            try { return ProjectShareCrypto.Base64UrlDecode(DpapiSecretProtector.Unprotect(protectedKey)); }
            catch { return null; }
        }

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
            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";

            byte[] utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(record, WriteIndentedOptions);

            lock (SharedIoLock)
            {
                try
                {
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(utf8Bytes, 0, utf8Bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }
                    File.Move(tempPath, targetPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { }
                    }
                }
            }
        }

        public List<TransferRecord> LoadTransferRecords(string? projectId = null)
        {
            string dir = GetHistoryDirectory();
            var records = new List<TransferRecord>();

            lock (SharedIoLock)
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

            lock (SharedIoLock)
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
