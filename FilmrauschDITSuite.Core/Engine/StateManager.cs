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
        private readonly string _dataDirectory;
        private readonly object _ioLock = new();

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
            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(data, options);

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

        public void SaveSettings(AppSettings settings) => SaveJson("PingPong_Settings.json", settings);
        public AppSettings LoadSettings() => LoadJson<AppSettings>("PingPong_Settings.json") ?? new AppSettings();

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
    }
}
