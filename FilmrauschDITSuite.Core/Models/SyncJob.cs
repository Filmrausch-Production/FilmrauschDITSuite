using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public enum SyncJobStatus
    {
        Queued,
        Running,
        Paused,
        Hardware_Wait,
        Completed,
        Failed,
        Cancelled
    }

    public class SyncJob : INotifyPropertyChanged
    {
        private SyncJobStatus _status = SyncJobStatus.Queued;
        private double _liveProgressPercent;
        private string _livePhaseBadge = "Queued";
        private string _livePhaseBadgeColor = "#93C5FD";
        private string _liveDetailLine = "Waiting to start...";
        private string _startedTimeLabel = DateTime.Now.ToString("HH:mm");

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
        public string SideA { get; set; } = string.Empty;
        public string SideB { get; set; } = string.Empty;
        public string SideAVolumeSerial { get; set; } = string.Empty;
        public string SideBVolumeSerial { get; set; } = string.Empty;
        public string ProjectId { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string ShootDay { get; set; } = string.Empty;

        // N-Way Multi-Folder Sync Payload (when running a multi-peer SyncProfile)
        [JsonIgnore]
        public SyncProfile? MultiPeerProfile { get; set; }

        [JsonIgnore]
        public MultiSyncPlan? PrecomputedPlan { get; set; }

        // 1 -> N Simultaneous Camera Card Offload Payload
        [JsonIgnore]
        public OffloadRequest? OffloadRequest { get; set; }

        // Settings for this specific job
        public string ProxyMode { get; set; } = "Standard (Sync Everything)";
        public string VerificationMode { get; set; } = "xxHash64 (Ultra-Fast Camera Standard)";
        public string Ignore { get; set; } = string.Empty;
        public int HashRetries { get; set; } = 3;
        public bool IsAdHoc { get; set; }
        public int FollowUpPassNumber { get; set; } = 0;

        public SyncJobStatus Status
        {
            get => _status;
            set
            {
                if (_status != value)
                {
                    _status = value;
                    OnPropertyChanged();
                }
            }
        }

        [JsonIgnore]
        public double LiveProgressPercent
        {
            get => _liveProgressPercent;
            set { if (Math.Abs(_liveProgressPercent - value) > 0.05) { _liveProgressPercent = value; OnPropertyChanged(); } }
        }

        [JsonIgnore]
        public string LivePhaseBadge
        {
            get => _livePhaseBadge;
            set { if (_livePhaseBadge != value) { _livePhaseBadge = value; OnPropertyChanged(); } }
        }

        [JsonIgnore]
        public string LivePhaseBadgeColor
        {
            get => _livePhaseBadgeColor;
            set { if (_livePhaseBadgeColor != value) { _livePhaseBadgeColor = value; OnPropertyChanged(); } }
        }

        [JsonIgnore]
        public string LiveDetailLine
        {
            get => _liveDetailLine;
            set { if (_liveDetailLine != value) { _liveDetailLine = value; OnPropertyChanged(); } }
        }

        [JsonIgnore]
        public string StartedTimeLabel
        {
            get => _startedTimeLabel;
            set { if (_startedTimeLabel != value) { _startedTimeLabel = value; OnPropertyChanged(); } }
        }

        [JsonIgnore]
        public string OriginTypeBadge => OffloadRequest != null ? "OFFLOAD" : "SYNC";

        [JsonIgnore]
        public string OriginDisplay
        {
            get
            {
                string proj = !string.IsNullOrWhiteSpace(ProjectName) ? ProjectName.Trim() : "GLOBAL";
                string jobLabel = OffloadRequest != null
                    ? OffloadRequest.EffectiveJobName
                    : (MultiPeerProfile != null && !string.IsNullOrWhiteSpace(MultiPeerProfile.Name)
                        ? MultiPeerProfile.Name
                        : Name);
                return $"{proj}  •  {OriginTypeBadge}: {jobLabel}";
            }
        }
    }
}