using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public enum DriveSerialSource
    {
        Unknown = 0,
        CardOrDrive = 1,
        ReaderShared = 2,
        VolumeOnly = 3
    }

    public class VolumeEntity : INotifyPropertyChanged
    {
        private string _serial = "UNKNOWN";
        private string _physicalDiskSerial = string.Empty;
        private string _diskModel = string.Empty;
        private string _busTypeDisplay = string.Empty;
        private DriveSerialSource _serialSource = DriveSerialSource.Unknown;
        private bool _isReaderSerialUnreliable;
        private List<string> _observedVolumeSignatures = new();
        private string _linkedCameraName = string.Empty;
        private string _linkedPresetId = string.Empty;
        private bool _hasSeenBefore;
        private string _lastKnownLetter = string.Empty;
        private string _hardwareName = "Local Disk";
        private string _customLabel = string.Empty;
        private string _roleTag = string.Empty;
        private string _tapeColorHex = string.Empty;
        private bool _isHidden;
        private int _sortOrder = int.MaxValue;
        private bool _isEjectable;
        private bool _isVirtualDrive;
        private bool _isUsedInActiveProject;
        private int _activeProjectUsageCount;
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
                    OnPropertyChanged(nameof(EffectiveHardwareId));
                    OnPropertyChanged(nameof(ShortHardwareId));
                    OnPropertyChanged(nameof(IsFakeFormatted));
                    OnPropertyChanged(nameof(ShowFakeFormatMenuItem));
                    OnPropertyChanged(nameof(ShowRestoreFakeFormatMenuItem));
                }
            }
        }

        /// <summary>
        /// Physical disk/card hardware serial queried via IOCTL_STORAGE_QUERY_PROPERTY.
        /// Survives reformatting (unlike the filesystem volume serial).
        /// </summary>
        public string PhysicalDiskSerial
        {
            get => _physicalDiskSerial;
            set
            {
                if (SetField(ref _physicalDiskSerial, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(EffectiveHardwareId));
                    OnPropertyChanged(nameof(ShortHardwareId));
                    OnPropertyChanged(nameof(HardwareSubtext));
                }
            }
        }

        public string DiskModel
        {
            get => _diskModel;
            set => SetField(ref _diskModel, value ?? string.Empty);
        }

        public string BusTypeDisplay
        {
            get => _busTypeDisplay;
            set => SetField(ref _busTypeDisplay, value ?? string.Empty);
        }

        public DriveSerialSource SerialSource
        {
            get => _serialSource;
            set
            {
                if (SetField(ref _serialSource, value))
                {
                    OnPropertyChanged(nameof(SerialSourceBadgeText));
                    OnPropertyChanged(nameof(EffectiveHardwareId));
                    OnPropertyChanged(nameof(ShortHardwareId));
                }
            }
        }

        /// <summary>
        /// True when a USB card reader reports its own fixed serial for different inserted cards.
        /// When true, automatic drive recognition is disabled safely for this drive.
        /// </summary>
        public bool IsReaderSerialUnreliable
        {
            get => _isReaderSerialUnreliable;
            set
            {
                if (SetField(ref _isReaderSerialUnreliable, value))
                {
                    OnPropertyChanged(nameof(SerialSourceBadgeText));
                    OnPropertyChanged(nameof(CanAutoRecognize));
                    OnPropertyChanged(nameof(EffectiveHardwareId));
                    OnPropertyChanged(nameof(ShortHardwareId));
                }
            }
        }

        public List<string> ObservedVolumeSignatures
        {
            get => _observedVolumeSignatures;
            set => _observedVolumeSignatures = value ?? new List<string>();
        }

        public string LinkedCameraName
        {
            get => _linkedCameraName;
            set => SetField(ref _linkedCameraName, value ?? string.Empty);
        }

        public string LinkedPresetId
        {
            get => _linkedPresetId;
            set => SetField(ref _linkedPresetId, value ?? string.Empty);
        }

        public bool HasSeenBefore
        {
            get => _hasSeenBefore;
            set
            {
                if (SetField(ref _hasSeenBefore, value))
                {
                    OnPropertyChanged(nameof(HardwareSubtext));
                }
            }
        }

        /// <summary>
        /// Stable hardware identifier: physical disk serial when present and reliable, otherwise filesystem volume serial.
        /// </summary>
        [JsonIgnore]
        public string EffectiveHardwareId =>
            !string.IsNullOrWhiteSpace(_physicalDiskSerial) && !_isReaderSerialUnreliable
                ? _physicalDiskSerial
                : _serial;

        [JsonIgnore]
        public string ShortHardwareId
        {
            get
            {
                string id = EffectiveHardwareId;
                if (string.IsNullOrWhiteSpace(id)) return "UNKNOWN";
                return id.Length > 6 ? "…" + id.Substring(id.Length - 4) : id;
            }
        }

        [JsonIgnore]
        public bool CanAutoRecognize =>
            !_isReaderSerialUnreliable &&
            !IsVirtualDrive &&
            !string.IsNullOrWhiteSpace(EffectiveHardwareId) &&
            !string.Equals(EffectiveHardwareId, "UNKNOWN", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(EffectiveHardwareId, "00000000", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public string SerialSourceBadgeText => _isReaderSerialUnreliable || _serialSource == DriveSerialSource.ReaderShared
            ? "reader, not the card"
            : _serialSource switch
            {
                DriveSerialSource.CardOrDrive => "hardware serial (survives format)",
                DriveSerialSource.VolumeOnly => "volume serial (changes on format)",
                _ => "unknown"
            };

        [JsonIgnore]
        public bool IsFakeFormatted =>
            string.Equals(_roleTag, "FAKE-FORMATTED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_serial, "FAKE-FORMATTED", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool ShowFakeFormatMenuItem => !IsVirtualDrive && IsEjectable && !IsFakeFormatted;

        [JsonIgnore]
        public bool ShowRestoreFakeFormatMenuItem => !IsVirtualDrive && IsFakeFormatted;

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

        /// <summary>
        /// Quick role preset chip (e.g., "MASTER RAID", "BACKUP B", "SHUTTLE", "CAMERA CARD").
        /// </summary>
        public string RoleTag
        {
            get => _roleTag;
            set
            {
                if (SetField(ref _roleTag, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasRoleTag));
                    OnPropertyChanged(nameof(HasAnyBadge));
                }
            }
        }

        /// <summary>
        /// Gaff-tape accent color hex (e.g., "#EAB308", "#3B82F6", "#10B981", "#EF4444", "#A855F7", "#F97316").
        /// </summary>
        public string TapeColorHex
        {
            get => _tapeColorHex;
            set
            {
                if (SetField(ref _tapeColorHex, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(EffectiveTapeColor));
                    OnPropertyChanged(nameof(HasTapeColor));
                }
            }
        }

        [JsonIgnore]
        public string ShortCompactName
        {
            get
            {
                string name = (DisplayName ?? string.Empty).Trim();
                if (name.Length <= 6) return name;
                return name.Substring(0, 6);
            }
        }

        [JsonIgnore]
        public string CollapsedStatusDotColor =>
            IsBusyInTransfer ? "#F5B14C"
            : UsedPercentage >= 95 ? "#FF8A8A"
            : "#34D399";

        [JsonIgnore]
        public string CollapsedTooltipText
        {
            get
            {
                var parts = new List<string>
                {
                    $"{LastKnownLetter} {DisplayName}",
                    HardwareSubtext,
                    StorageText
                };
                if (IsUsedInActiveProject && !string.IsNullOrWhiteSpace(ProjectUsageBadge))
                    parts.Add($"Active project: {ProjectUsageBadge}");
                if (HasRoleTag)
                    parts.Add($"Role: {RoleTag}");
                if (IsBusyInTransfer)
                    parts.Add("Status: Active transfer in progress");
                return string.Join("\n", parts);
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
                string snDisplay = !string.IsNullOrWhiteSpace(_physicalDiskSerial) && !_isReaderSerialUnreliable
                    ? (_physicalDiskSerial.Length > 14 ? _physicalDiskSerial.Substring(0, 14) : _physicalDiskSerial)
                    : ShortSerial;
                string kindPrefix = IsVirtualDrive
                    ? "Cloud / Virtual"
                    : (_hasSeenBefore ? $"SN {snDisplay} • seen before" : $"SN {snDisplay}");
                return !string.IsNullOrWhiteSpace(CustomLabel)
                    ? $"{HardwareName} • {kindPrefix}"
                    : kindPrefix;
            }
        }

        [JsonIgnore]
        private string ShortSerial => Serial.Length > 14 ? Serial.Substring(0, 14) : Serial;

        [JsonIgnore]
        public bool HasRoleTag => !string.IsNullOrWhiteSpace(_roleTag);

        [JsonIgnore]
        public bool HasAnyBadge => _isUsedInActiveProject || HasRoleTag;

        [JsonIgnore]
        public bool HasTapeColor => !string.IsNullOrWhiteSpace(_tapeColorHex);

        /// <summary>
        /// Left gaff-tape bar color: custom tape color if set, subtle gold if used in active project, else muted slate.
        /// </summary>
        [JsonIgnore]
        public string EffectiveTapeColor => !string.IsNullOrWhiteSpace(_tapeColorHex)
            ? _tapeColorHex
            : (_isUsedInActiveProject ? "#DFCA9B" : "#27272A");

        [JsonIgnore]
        public bool IsUsedInActiveProject
        {
            get => _isUsedInActiveProject;
            set
            {
                if (SetField(ref _isUsedInActiveProject, value))
                {
                    OnPropertyChanged(nameof(EffectiveTapeColor));
                    OnPropertyChanged(nameof(ProjectUsageBadge));
                    OnPropertyChanged(nameof(HasAnyBadge));
                }
            }
        }

        [JsonIgnore]
        public int ActiveProjectUsageCount
        {
            get => _activeProjectUsageCount;
            set
            {
                if (SetField(ref _activeProjectUsageCount, value))
                {
                    OnPropertyChanged(nameof(ProjectUsageBadge));
                }
            }
        }

        [JsonIgnore]
        public string ProjectUsageBadge => _activeProjectUsageCount switch
        {
            <= 0 => string.Empty,
            1 => "★ 1 PROFILE",
            _ => $"★ {_activeProjectUsageCount} PROFILES"
        };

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
        public string StorageText
        {
            get
            {
                if (TotalSpaceGB <= 0) return "Storage info unavailable";
                string free = FreeSpaceGB >= 1000 ? $"{FreeSpaceGB / 1024.0:F2} TB" : $"{FreeSpaceGB:F1} GB";
                string total = TotalSpaceGB >= 1000 ? $"{TotalSpaceGB / 1024.0:F2} TB" : $"{TotalSpaceGB:F1} GB";
                return $"{free} free / {total}";
            }
        }

        private bool _isFolderTreeExpanded;

        [JsonIgnore]
        public bool IsFolderTreeExpanded
        {
            get => _isFolderTreeExpanded;
            set
            {
                if (SetField(ref _isFolderTreeExpanded, value))
                {
                    OnPropertyChanged(nameof(FolderTreeToggleGlyph));
                }
            }
        }

        [JsonIgnore]
        public string FolderTreeToggleGlyph => _isFolderTreeExpanded ? "▾" : "▸";

        [JsonIgnore]
        public System.Collections.ObjectModel.ObservableCollection<VolumeFolderNode> RootFolders { get; } = new();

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
