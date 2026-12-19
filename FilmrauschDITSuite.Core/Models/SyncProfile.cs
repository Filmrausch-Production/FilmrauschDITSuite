using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public class SyncProfile : INotifyPropertyChanged
    {
        private string _syncId = Guid.NewGuid().ToString();
        private string? _projectId; // null = Global / Standalone sync (not tied to any project)
        private string _name = "New Multi-Folder Sync";
        private List<string> _peerFolders = new();
        private Dictionary<string, string> _peerVolumeSerials = new(StringComparer.OrdinalIgnoreCase);

        // Kept for backwards compatibility when reading older SyncProfiles.json files
        private string _sourceFolder = string.Empty;
        private string _sourceVolumeSerial = string.Empty;
        private List<string> _destinationFolders = new();
        private Dictionary<string, string> _destinationVolumeSerials = new();

        private string _ignore = string.Empty;
        private ExcludeRuleMode _ignoreMode = ExcludeRuleMode.InheritAndAdd;
        private string _proxyMode = "Standard (Sync Everything)";
        private bool _includeHeavyMedia = true;
        private bool _includeProxies = true;
        private bool _includeOtherFiles = true;
        private string _verificationMode = "xxHash64 (Ultra-Fast Camera Standard)";
        private int _hashRetries = 3;
        private bool _watchdogAutoStart;
        private bool _isWatchdogActive;

        public bool WatchdogAutoStart
        {
            get => _watchdogAutoStart;
            set => SetField(ref _watchdogAutoStart, value);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string SyncID
        {
            get => _syncId;
            set => SetField(ref _syncId, value);
        }

        /// <summary>
        /// ProjectId this sync belongs to, or null if it is a Global / Standalone sync.
        /// </summary>
        public string? ProjectId
        {
            get => _projectId;
            set
            {
                if (SetField(ref _projectId, string.IsNullOrWhiteSpace(value) ? null : value))
                {
                    OnPropertyChanged(nameof(IsGlobal));
                    OnPropertyChanged(nameof(ScopeBadgeText));
                }
            }
        }

        [JsonIgnore]
        public bool IsGlobal => string.IsNullOrWhiteSpace(_projectId);

        [JsonIgnore]
        public string ScopeBadgeText => IsGlobal ? "GLOBAL SYNC" : "PROJECT SYNC";

        public string Name
        {
            get => _name;
            set => SetField(ref _name, value);
        }

        /// <summary>
        /// All member folders/drives participating in N-way Smart Mirror synchronization.
        /// </summary>
        public List<string> PeerFolders
        {
            get => _peerFolders;
            set
            {
                if (SetField(ref _peerFolders, value ?? new List<string>()))
                {
                    RefreshComputedStatuses();
                }
            }
        }

        public Dictionary<string, string> PeerVolumeSerials
        {
            get => _peerVolumeSerials;
            set => SetField(
                ref _peerVolumeSerials,
                value != null
                    ? new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        // Legacy fields preserved for JSON migration compatibility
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
            set => SetField(ref _destinationFolders, value ?? new List<string>());
        }

        public Dictionary<string, string> DestinationVolumeSerials
        {
            get => _destinationVolumeSerials;
            set => SetField(
                ref _destinationVolumeSerials,
                value != null
                    ? new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        public string Ignore
        {
            get => _ignore;
            set => SetField(ref _ignore, value);
        }

        public ExcludeRuleMode IgnoreMode
        {
            get => _ignoreMode;
            set => SetField(ref _ignoreMode, value);
        }

        public string ProxyMode
        {
            get => _proxyMode;
            set => SetField(ref _proxyMode, value);
        }

        public bool IncludeHeavyMedia
        {
            get => _includeHeavyMedia;
            set
            {
                if (SetField(ref _includeHeavyMedia, value))
                    OnPropertyChanged(nameof(ContentFilterSummary));
            }
        }

        public bool IncludeProxies
        {
            get => _includeProxies;
            set
            {
                if (SetField(ref _includeProxies, value))
                    OnPropertyChanged(nameof(ContentFilterSummary));
            }
        }

        public bool IncludeOtherFiles
        {
            get => _includeOtherFiles;
            set
            {
                if (SetField(ref _includeOtherFiles, value))
                    OnPropertyChanged(nameof(ContentFilterSummary));
            }
        }

        [JsonIgnore]
        public string ContentFilterSummary
        {
            get
            {
                if (_includeHeavyMedia && _includeProxies && _includeOtherFiles) return "All Media & Files";
                var parts = new List<string>();
                if (_includeHeavyMedia) parts.Add("Heavy Media");
                if (_includeProxies) parts.Add("Proxies");
                if (_includeOtherFiles) parts.Add("Project & Other");
                return parts.Count == 0 ? "Nothing Selected" : string.Join(" + ", parts);
            }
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

        // --- POST-SYNC AUTO-PROXY & CLOUD DELIVERY ---
        public bool AutoGenerateProxies { get; set; } = false;
        public OffloadProxyTargetMode AutoProxyTargetMode { get; set; } = OffloadProxyTargetMode.AllBackups;
        public List<string> AutoProxySelectedPeerFolders { get; set; } = new();
        public string AutoProxyCustomLocationRoot { get; set; } = string.Empty;
        public bool AutoProxyIncludeProxySubfolder { get; set; } = true;
        public ProxyCodecPreset AutoProxyCodecPreset { get; set; } = ProxyCodecPreset.H264Editorial;
        public ProxyResolutionMode AutoProxyResolutionMode { get; set; } = ProxyResolutionMode.HD1080p;
        public int AutoProxyBitrateMbps { get; set; } = 8;
        public bool AutoProxyUseGpu { get; set; } = true;
        public string AutoProxyLutPath { get; set; } = string.Empty;
        public bool AutoProxyBurnInTimecode { get; set; } = false;
        public bool AutoProxyBurnInClipName { get; set; } = false;
        public bool AutoProxyQueueToCloud { get; set; } = false;
        public bool AutoCloudUploadSyncedFiles { get; set; } = false;
        /// <summary>
        /// Specific Cloud Delivery Target IDs for this Sync Profile (empty = all enabled targets).
        /// </summary>
        public List<string> AutoCloudTargetIds { get; set; } = new();
        /// <summary>
        /// Optional custom cloud subfolder or pasted folder link override for this Sync Profile (e.g., "Day01/CamA_Proxies").
        /// </summary>
        public string AutoCloudCustomSubFolder { get; set; } = string.Empty;

        [JsonIgnore]
        public bool HasAutoCloudBadge => AutoProxyQueueToCloud || AutoCloudUploadSyncedFiles;

        /// <summary>
        /// Migrates legacy SourceFolder + DestinationFolders into PeerFolders automatically.
        /// </summary>
        public void EnsurePeersMigrated()
        {
            if (_peerFolders.Count == 0)
            {
                var combined = new List<string>();
                if (!string.IsNullOrWhiteSpace(_sourceFolder)) combined.Add(_sourceFolder);
                foreach (var d in _destinationFolders)
                {
                    if (!string.IsNullOrWhiteSpace(d) && !combined.Contains(d, StringComparer.OrdinalIgnoreCase))
                    {
                        combined.Add(d);
                    }
                }

                if (combined.Count > 0)
                {
                    _peerFolders = combined;
                    if (!string.IsNullOrWhiteSpace(_sourceFolder) && !string.IsNullOrWhiteSpace(_sourceVolumeSerial))
                    {
                        _peerVolumeSerials[_sourceFolder] = _sourceVolumeSerial;
                    }
                    foreach (var kv in _destinationVolumeSerials)
                    {
                        _peerVolumeSerials[kv.Key] = kv.Value;
                    }
                }
            }

            if (_includeHeavyMedia && _includeProxies && _includeOtherFiles && !string.IsNullOrWhiteSpace(_proxyMode))
            {
                if (_proxyMode.Contains("Proxies Only", StringComparison.OrdinalIgnoreCase))
                {
                    _includeHeavyMedia = false;
                    _includeProxies = true;
                    _includeOtherFiles = false;
                }
                else if (_proxyMode.Contains("Exclude Heavy", StringComparison.OrdinalIgnoreCase))
                {
                    _includeHeavyMedia = false;
                    _includeProxies = true;
                    _includeOtherFiles = true;
                }
            }
        }

        [JsonIgnore]
        public List<PeerFolderStatus> PeerStatuses => _peerFolders
            .Select(p => new PeerFolderStatus
            {
                Path = p,
                IsOnline = !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)
            })
            .ToList();

        [JsonIgnore]
        public string PeersHeadline
        {
            get
            {
                int online = _peerFolders.Count(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p));
                return $"Synced Locations: {online} of {_peerFolders.Count} online (Smart Mirror)";
            }
        }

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

        public void RefreshComputedStatuses()
        {
            OnPropertyChanged(nameof(PeerFolders));
            OnPropertyChanged(nameof(PeerStatuses));
            OnPropertyChanged(nameof(PeersHeadline));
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
