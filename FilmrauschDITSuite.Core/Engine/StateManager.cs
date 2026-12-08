using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Engine
{
    public class StateManager
    {
        private readonly string _dataDirectory;

        public StateManager()
        {
            // Point to %LOCALAPPDATA%\FilmrauschDITSuite
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _dataDirectory = Path.Combine(localAppData, "FilmrauschDITSuite");

            if (!Directory.Exists(_dataDirectory))
            {
                Directory.CreateDirectory(_dataDirectory);
            }
        }

        // Generic Save Method
        private void SaveJson<T>(string fileName, T data)
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(data, options);
            File.WriteAllText(Path.Combine(_dataDirectory, fileName), json);
        }

        // Generic Load Method
        private T? LoadJson<T>(string fileName)
        {
            var filePath = Path.Combine(_dataDirectory, fileName);
            if (!File.Exists(filePath)) return default;

            var json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<T>(json);
        }

        // --- SPECIFIC API CALLS ---

        public void SaveVolumes(List<VolumeEntity> volumes) => SaveJson("PingPong_Volumes.json", volumes);
        public List<VolumeEntity> LoadVolumes() => LoadJson<List<VolumeEntity>>("PingPong_Volumes.json") ?? new List<VolumeEntity>();

        public void SaveSettings(AppSettings settings) => SaveJson("PingPong_Settings.json", settings);
        public AppSettings LoadSettings() => LoadJson<AppSettings>("PingPong_Settings.json") ?? new AppSettings();

        public void SaveProfiles(List<SyncJob> profiles) => SaveJson("PingPong_Profiles.json", profiles);
        public List<SyncJob> LoadProfiles() => LoadJson<List<SyncJob>>("PingPong_Profiles.json") ?? new List<SyncJob>();

        public void SaveFolderState(string folderId, Dictionary<string, FileStateEntity> state) => SaveJson($"State_{folderId}.json", state);
        public Dictionary<string, FileStateEntity> LoadFolderState(string folderId) => LoadJson<Dictionary<string, FileStateEntity>>($"State_{folderId}.json") ?? new Dictionary<string, FileStateEntity>();
        
        // --- SYNC PROFILES ---
        public void SaveSyncProfiles(List<SyncProfile> profiles) => SaveJson("SyncProfiles.json", profiles);
        public List<SyncProfile> LoadSyncProfiles() => LoadJson<List<SyncProfile>>("SyncProfiles.json") ?? new List<SyncProfile>();
    }
}