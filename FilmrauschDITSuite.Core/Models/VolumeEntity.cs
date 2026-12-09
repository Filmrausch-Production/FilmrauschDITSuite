using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public class VolumeEntity : INotifyPropertyChanged
    {
        private string _serial = "UNKNOWN";
        private string _lastKnownLetter = string.Empty;
        private string _hardwareName = "Local Disk";
        private string _customLabel = string.Empty;
        private bool _isHidden;
        private int _sortOrder = int.MaxValue;
        private bool _isEjectable;
        private bool _isVirtualDrive;
        private double _totalSpaceGb;
        private double _freeSpaceGb;
        private double _usedPercentage;
        private bool _isBusyInTransfer;
        private bool _isEditingLabel;

        public event PropertyChangedEventHandler? PropertyChanged;

        // Saved to PingPong_Volumes.json
        public string Serial
        {
            get => _serial;
            set
            {
                if (SetField(ref _serial, value))
                {
                    OnPropertyChanged(nameof(HybridKey));
                    OnPropertyChanged(nameof(HardwareSubtext));
                }
            }
        }

        public string LastKnownLetter
        {
            get => _lastKnownLetter;
            set
            {
                if (SetField(ref _lastKnownLetter, value))
                {
                    OnPropertyChanged(nameof(HybridKey));
                    OnPropertyChanged(nameof(IsSystemDrive));
                    OnPropertyChanged(nameof(CanEject));
                }
            }
        }

        public string HardwareName
        {
            get => _hardwareName;
            set
            {
                if (SetField(ref _hardwareName, value))
                {
                    OnPropertyChanged(nameof(DisplayName));
                    OnPropertyChanged(nameof(HardwareSubtext));
                }
            }
        }

        public string CustomLabel
        {
            get => _customLabel;
            set
            {
                if (SetField(ref _customLabel, value))
                {
                    OnPropertyChanged(nameof(DisplayName));
                    OnPropertyChanged(nameof(HardwareSubtext));
                }
            }
        }

        public bool IsHidden
        {
            get => _isHidden;
            set => SetField(ref _isHidden, value);
        }

        public int SortOrder
        {
            get => _sortOrder;
            set => SetField(ref _sortOrder, value);
        }

        public DateTime FirstSeen { get; set; }

        // --- LIVE RUNTIME TELEMETRY & UI PROPERTIES (NOT SERIALIZED) ---

        [JsonIgnore]
        public string HybridKey => $"{Serial}_{LastKnownLetter}";

        [JsonIgnore]
        public string DisplayName => !string.IsNullOrWhiteSpace(CustomLabel)
            ? CustomLabel
            : HardwareName;

        [JsonIgnore]
        public string HardwareSubtext
        {
            get
            {
                string kindPrefix = IsVirtualDrive ? "Cloud / Virtual" : $"SN {ShortSerial}";
                return !string.IsNullOrWhiteSpace(CustomLabel)
                    ? $"{HardwareName} • {kindPrefix}"
                    : kindPrefix;
            }
        }

        [JsonIgnore]
        private string ShortSerial => Serial.Length > 14 ? Serial.Substring(0, 14) : Serial;

        [JsonIgnore]
        public bool IsSystemDrive
        {
            get
            {
                string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
                return !string.IsNullOrEmpty(sysRoot) &&
                       string.Equals(
                           LastKnownLetter.TrimEnd('\\') + "\\",
                           sysRoot.TrimEnd('\\') + "\\",
                           StringComparison.OrdinalIgnoreCase);
            }
        }

        [JsonIgnore]
        public bool IsVirtualDrive
        {
            get => _isVirtualDrive;
            set
            {
                if (SetField(ref _isVirtualDrive, value))
                {
                    OnPropertyChanged(nameof(HardwareSubtext));
                    OnPropertyChanged(nameof(CanEject));
                }
            }
        }

        [JsonIgnore]
        public bool IsEjectable
        {
            get => _isEjectable;
            set
            {
                if (SetField(ref _isEjectable, value))
                {
                    OnPropertyChanged(nameof(CanEject));
                }
            }
        }

        [JsonIgnore]
        public bool IsBusyInTransfer
        {
            get => _isBusyInTransfer;
            set
            {
                if (SetField(ref _isBusyInTransfer, value))
                {
                    OnPropertyChanged(nameof(CanEject));
                }
            }
        }

        [JsonIgnore]
        public bool CanEject => IsEjectable && !IsVirtualDrive && !IsSystemDrive && !IsBusyInTransfer;

        [JsonIgnore]
        public bool IsEditingLabel
        {
            get => _isEditingLabel;
            set => SetField(ref _isEditingLabel, value);
        }

        [JsonIgnore]
        public double TotalSpaceGB
        {
            get => _totalSpaceGb;
            set
            {
                if (SetField(ref _totalSpaceGb, value))
                {
                    OnPropertyChanged(nameof(StorageText));
                }
            }
        }

        [JsonIgnore]
        public double FreeSpaceGB
        {
            get => _freeSpaceGb;
            set
            {
                if (SetField(ref _freeSpaceGb, value))
                {
                    OnPropertyChanged(nameof(StorageText));
                }
            }
        }

        [JsonIgnore]
        public double UsedPercentage
        {
            get => _usedPercentage;
            set => SetField(ref _usedPercentage, value);
        }

        [JsonIgnore]
        public string StorageText => TotalSpaceGB > 0
            ? $"{FreeSpaceGB:F1} GB free of {TotalSpaceGB:F1} GB"
            : "Storage info unavailable";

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
