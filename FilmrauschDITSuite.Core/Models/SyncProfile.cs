using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public class SyncProfile : INotifyPropertyChanged
    {
        private string _syncId = Guid.NewGuid().ToString();
        private string _name = "New Sync Profile";
        private string _sourceFolder = string.Empty;
        private string _sourceVolumeSerial = string.Empty;
        private List<string> _destinationFolders = new();
        private Dictionary<string, string> _destinationVolumeSerials = new();
        private string _ignore = string.Empty;
        private string _proxyMode = "Standard (Sync Everything)";
        private string _verificationMode = "xxHash64 (Ultra-Fast Camera Standard)";
        private int _hashRetries = 3;
        private bool _isWatchdogActive;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string SyncID
        {
            get => _syncId;
            set => SetField(ref _syncId, value);
        }

        public string Name
        {
            get => _name;
            set => SetField(ref _name, value);
        }

        public string SourceFolder
        {
            get => _sourceFolder;
            set => SetField(ref _sourceFolder, value);
        }

        public string SourceVolumeSerial
        {
            get => _sourceVolumeSerial;
            set => SetField(ref _sourceVolumeSerial, value ?? string.Empty);
        }

        public List<string> DestinationFolders
        {
            get => _destinationFolders;
            set
            {
                if (SetField(ref _destinationFolders, value ?? new List<string>()))
                {
                    OnPropertyChanged(nameof(DestinationsSummary));
                }
            }
        }

        public Dictionary<string, string> DestinationVolumeSerials
        {
            get => _destinationVolumeSerials;
            set => SetField(ref _destinationVolumeSerials, value ?? new Dictionary<string, string>());
        }

        public string Ignore
        {
            get => _ignore;
            set => SetField(ref _ignore, value);
        }

        public string ProxyMode
        {
            get => _proxyMode;
            set => SetField(ref _proxyMode, value);
        }

        public string VerificationMode
        {
            get => _verificationMode;
            set => SetField(ref _verificationMode, value);
        }

        public int HashRetries
        {
            get => _hashRetries;
            set => SetField(ref _hashRetries, value);
        }

        [JsonIgnore]
        public string DestinationsSummary => _destinationFolders.Count > 0
            ? $"Targets ({_destinationFolders.Count}): {string.Join("  •  ", _destinationFolders)}"
            : "Targets: None configured";

        [JsonIgnore]
        public bool IsWatchdogActive
        {
            get => _isWatchdogActive;
            set
            {
                if (SetField(ref _isWatchdogActive, value))
                {
                    OnPropertyChanged(nameof(WatchdogButtonText));
                }
            }
        }

        [JsonIgnore]
        public string WatchdogButtonText => _isWatchdogActive ? "● Watchdog ON" : "Watchdog";

        public void NotifyDestinationsChanged()
        {
            OnPropertyChanged(nameof(DestinationFolders));
            OnPropertyChanged(nameof(DestinationsSummary));
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
