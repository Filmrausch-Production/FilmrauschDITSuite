using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public enum CloudProviderType
    {
        MountedCloudFolder, // Google Drive for Desktop (G:\, H:\, I:\), Dropbox, OneDrive, NAS
        S3Compatible,       // AWS S3, Cloudflare R2, Backblaze B2, Wasabi, MinIO
        RcloneDirectCloud   // Direct Google Drive / Dropbox / OneDrive via rclone + pasted folder link!
    }

    public enum CloudUploadStatus
    {
        Queued,
        Uploading,
        Paused,
        Completed,
        Failed,
        Cancelled
    }

    public class CloudDeliveryTarget : INotifyPropertyChanged
    {
        private string _targetId = Guid.NewGuid().ToString("N");
        private string _name = "Editorial Cloud Delivery";
        private string? _projectId;
        private CloudProviderType _providerType = CloudProviderType.MountedCloudFolder;
        private string _destinationPath = string.Empty;
        private string _s3EndpointUrl = string.Empty;
        private string _s3BucketName = string.Empty;
        private string _s3Region = "auto";
        private string _s3AccessKeyId = string.Empty;
        private string _s3SecretAccessKey = string.Empty;
        private string _s3KeyPrefix = string.Empty;
        private string _rcloneRemoteName = string.Empty;
        private string _rcloneCloudKind = "drive"; // "drive" | "dropbox" | "onedrive" | "webdav"
        private string _rcloneFolderLink = string.Empty;
        private string _rcloneRemoteSubPath = string.Empty;
        private bool _includeProxies = true;
        private bool _includeLutsAndSound = true;
        private bool _includeDailyReports = true;
        private bool _isEnabled = true;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string TargetId { get => _targetId; set => SetField(ref _targetId, value); }
        public string Name { get => _name; set => SetField(ref _name, value ?? string.Empty); }
        public string? ProjectId { get => _projectId; set => SetField(ref _projectId, value); }
        public CloudProviderType ProviderType
        {
            get => _providerType;
            set
            {
                if (SetField(ref _providerType, value))
                {
                    OnPropertyChanged(nameof(ProviderBadge));
                    OnPropertyChanged(nameof(EndpointSummary));
                }
            }
        }

        // Mounted Cloud Folder (Google Drive G:\, Dropbox, NAS, etc.)
        public string DestinationPath
        {
            get => _destinationPath;
            set
            {
                if (SetField(ref _destinationPath, value ?? string.Empty))
                    OnPropertyChanged(nameof(EndpointSummary));
            }
        }

        // S3-Compatible (AWS S3, Cloudflare R2, Backblaze B2, Wasabi)
        public string S3EndpointUrl { get => _s3EndpointUrl; set => SetField(ref _s3EndpointUrl, value ?? string.Empty); }
        public string S3BucketName
        {
            get => _s3BucketName;
            set
            {
                if (SetField(ref _s3BucketName, value ?? string.Empty))
                    OnPropertyChanged(nameof(EndpointSummary));
            }
        }
        public string S3Region { get => _s3Region; set => SetField(ref _s3Region, string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim()); }
        public string S3AccessKeyId { get => _s3AccessKeyId; set => SetField(ref _s3AccessKeyId, value ?? string.Empty); }
        public string S3SecretAccessKey { get => _s3SecretAccessKey; set => SetField(ref _s3SecretAccessKey, value ?? string.Empty); }
        public string S3KeyPrefix { get => _s3KeyPrefix; set => SetField(ref _s3KeyPrefix, value ?? string.Empty); }

        // Direct Cloud via rclone (Google Drive / Dropbox / OneDrive + pasted folder URL)
        public string RcloneRemoteName
        {
            get => _rcloneRemoteName;
            set { if (SetField(ref _rcloneRemoteName, value ?? string.Empty)) OnPropertyChanged(nameof(EndpointSummary)); }
        }
        public string RcloneCloudKind { get => _rcloneCloudKind; set => SetField(ref _rcloneCloudKind, string.IsNullOrWhiteSpace(value) ? "drive" : value.Trim()); }
        public string RcloneFolderLink
        {
            get => _rcloneFolderLink;
            set { if (SetField(ref _rcloneFolderLink, value ?? string.Empty)) OnPropertyChanged(nameof(EndpointSummary)); }
        }
        public string RcloneRemoteSubPath
        {
            get => _rcloneRemoteSubPath;
            set { if (SetField(ref _rcloneRemoteSubPath, value ?? string.Empty)) OnPropertyChanged(nameof(EndpointSummary)); }
        }

        // Content Filters
        public bool IncludeProxies { get => _includeProxies; set { if (SetField(ref _includeProxies, value)) OnPropertyChanged(nameof(ContentSummary)); } }
        public bool IncludeLutsAndSound { get => _includeLutsAndSound; set { if (SetField(ref _includeLutsAndSound, value)) OnPropertyChanged(nameof(ContentSummary)); } }
        public bool IncludeDailyReports { get => _includeDailyReports; set { if (SetField(ref _includeDailyReports, value)) OnPropertyChanged(nameof(ContentSummary)); } }
        public bool IsEnabled { get => _isEnabled; set => SetField(ref _isEnabled, value); }

        [JsonIgnore] public bool IsGlobal => string.IsNullOrWhiteSpace(ProjectId);
        [JsonIgnore] public string DisplayNameWithScope => IsGlobal ? $"[GLOBAL] {Name}" : Name;

        [JsonIgnore]
        public string ProviderBadge => ProviderType switch
        {
            CloudProviderType.S3Compatible => "S3 / R2",
            CloudProviderType.RcloneDirectCloud => RcloneCloudKind.ToLowerInvariant() switch
            {
                "drive" => "GOOGLE DRIVE",
                "dropbox" => "DROPBOX",
                "onedrive" => "ONEDRIVE",
                _ => "DIRECT CLOUD"
            },
            _ => "MOUNTED CLOUD"
        };

        [JsonIgnore]
        public string EndpointSummary => ProviderType switch
        {
            CloudProviderType.S3Compatible => $"s3://{S3BucketName}{(string.IsNullOrWhiteSpace(S3KeyPrefix) ? "" : "/" + S3KeyPrefix.Trim('/'))}",
            CloudProviderType.RcloneDirectCloud => !string.IsNullOrWhiteSpace(RcloneFolderLink)
                ? $"{RcloneRemoteName}: → {RcloneFolderLink}"
                : $"{RcloneRemoteName}:{RcloneRemoteSubPath}",
            _ => DestinationPath
        };

        [JsonIgnore]
        public string ContentSummary
        {
            get
            {
                var parts = new List<string>();
                if (IncludeProxies) parts.Add("Proxies");
                if (IncludeLutsAndSound) parts.Add("LUTs & Sound");
                if (IncludeDailyReports) parts.Add("Daily PDFs");
                return parts.Count > 0 ? string.Join(" + ", parts) : "Manual Only";
            }
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? prop = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public class CloudUploadItem : INotifyPropertyChanged
    {
        private string _itemId = Guid.NewGuid().ToString("N");
        private string _targetId = string.Empty;
        private string _targetName = string.Empty;
        private string _projectId = string.Empty;
        private string _sourceFilePath = string.Empty;
        private string _relativeTargetKey = string.Empty;
        private string _fileName = string.Empty;
        private long _sizeBytes;
        private long _bytesUploaded;
        private double _progressPercent;
        private double _speedMBps;
        private CloudUploadStatus _status = CloudUploadStatus.Queued;
        private string _errorMessage = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string ItemId { get => _itemId; set => SetField(ref _itemId, value); }
        public string TargetId { get => _targetId; set => SetField(ref _targetId, value ?? string.Empty); }
        public string TargetName { get => _targetName; set => SetField(ref _targetName, value ?? string.Empty); }
        public string ProjectId { get => _projectId; set => SetField(ref _projectId, value ?? string.Empty); }
        public string SourceFilePath { get => _sourceFilePath; set => SetField(ref _sourceFilePath, value ?? string.Empty); }
        public string RelativeTargetKey { get => _relativeTargetKey; set => SetField(ref _relativeTargetKey, value ?? string.Empty); }
        public string FileName { get => _fileName; set => SetField(ref _fileName, value ?? string.Empty); }
        public long SizeBytes { get => _sizeBytes; set { if (SetField(ref _sizeBytes, value)) { OnPropertyChanged(nameof(SizeText)); OnPropertyChanged(nameof(SpeedText)); } } }
        public long BytesUploaded { get => _bytesUploaded; set { if (SetField(ref _bytesUploaded, value)) { OnPropertyChanged(nameof(SizeText)); OnPropertyChanged(nameof(SpeedText)); } } }
        public double ProgressPercent { get => _progressPercent; set => SetField(ref _progressPercent, value); }
        public double SpeedMBps { get => _speedMBps; set { if (SetField(ref _speedMBps, value)) { OnPropertyChanged(nameof(SpeedText)); OnPropertyChanged(nameof(EstimatedRemaining)); } } }
        public CloudUploadStatus Status
        {
            get => _status;
            set
            {
                if (SetField(ref _status, value))
                {
                    OnPropertyChanged(nameof(StatusLabel));
                    OnPropertyChanged(nameof(StatusColor));
                    OnPropertyChanged(nameof(CanRetry));
                }
            }
        }
        public string ErrorMessage { get => _errorMessage; set => SetField(ref _errorMessage, value ?? string.Empty); }
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime? CompletedUtc { get; set; }

        [JsonIgnore] public string SizeText => $"{TransferFileRecord.FormatBytes(BytesUploaded)} / {TransferFileRecord.FormatBytes(SizeBytes)}";
        [JsonIgnore]
        public TimeSpan? EstimatedRemaining => Status == CloudUploadStatus.Uploading && SpeedMBps > 0.05 && SizeBytes > BytesUploaded
            ? FilmrauschDITSuite.Core.Engine.EtaEstimator.EstimateFromRate(SizeBytes - BytesUploaded, SpeedMBps * 1024.0 * 1024.0)
            : null;

        [JsonIgnore]
        public string SpeedText => SpeedMBps > 0.05
            ? (EstimatedRemaining.HasValue
                ? $"{SpeedMBps:F1} MB/s • {FilmrauschDITSuite.Core.Engine.EtaEstimator.FormatEta(EstimatedRemaining)}"
                : $"{SpeedMBps:F1} MB/s")
            : "—";
        [JsonIgnore] public string StatusLabel => Status.ToString().ToUpperInvariant();
        [JsonIgnore] public bool CanRetry => Status is CloudUploadStatus.Failed or CloudUploadStatus.Cancelled;
        [JsonIgnore]
        public string StatusColor => Status switch
        {
            CloudUploadStatus.Completed => "#10B981",
            CloudUploadStatus.Uploading => "#38BDF8",
            CloudUploadStatus.Paused => "#F59E0B",
            CloudUploadStatus.Failed => "#EF4444",
            _ => "#A1A1AA"
        };

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? prop = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
