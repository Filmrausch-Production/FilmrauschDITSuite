using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using FilmrauschDITSuite.Core.Engine;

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
        private long _liveBytesDone;
        private long _liveTotalBytes;
        private double _liveSpeedMBps;
        private int _liveFilesDone;
        private int _liveTotalFiles;
        private bool _liveIsScanning;
        private bool _liveIsPaused;
        private string _liveCurrentFileName = string.Empty;
        private string _liveEtaLabel = "calculating";
        private string _liveEtaClockTooltip = string.Empty;
        private readonly MonotonicEtaTracker _etaTracker = new();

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

        [JsonIgnore] public long LiveBytesDone => _liveBytesDone;
        [JsonIgnore] public long LiveTotalBytes => _liveTotalBytes;
        [JsonIgnore] public double LiveSpeedMBps => _liveSpeedMBps;
        [JsonIgnore] public bool LiveIsScanning => _liveIsScanning;
        [JsonIgnore] public bool LiveIsPaused => _liveIsPaused;
        [JsonIgnore] public string LiveCurrentFileName => _liveCurrentFileName;
        [JsonIgnore] public string LiveEtaLabel => _liveEtaLabel;
        [JsonIgnore] public string LiveEtaClockTooltip => _liveEtaClockTooltip;
        [JsonIgnore] public string LivePercentLabel => _liveIsScanning ? "Scanning" : $"{Math.Round(_liveProgressPercent):0}%";

        [JsonIgnore]
        public string LiveBytesSummary => _liveIsScanning || _liveTotalBytes <= 0
            ? "Scanning files..."
            : $"{CombinedProgressCalculator.FormatBytes(_liveBytesDone)} of {CombinedProgressCalculator.FormatBytes(_liveTotalBytes)}";

        [JsonIgnore]
        public string LiveFactsLine
        {
            get
            {
                var parts = new System.Collections.Generic.List<string>(3);
                if (!_liveIsPaused && !_liveIsScanning && _liveSpeedMBps > 0.05)
                    parts.Add($"{_liveSpeedMBps:0.0} MB/s");
                if (!string.IsNullOrWhiteSpace(_liveEtaLabel))
                    parts.Add(_liveEtaLabel);
                if (_liveTotalFiles > 0)
                    parts.Add($"{_liveFilesDone}/{_liveTotalFiles} files");
                return string.Join("  ·  ", parts);
            }
        }

        [JsonIgnore]
        public string PrimaryDestinationFolder =>
            OffloadRequest?.DestinationRoots.Count > 0 ? OffloadRequest.DestinationRoots[0]
            : MultiPeerProfile?.PeerFolders.Count > 0 ? MultiPeerProfile.PeerFolders[0]
            : SideB;

        public void UpdateTelemetry(
            long bytesDone,
            long totalBytes,
            double speedMBps,
            int filesDone,
            int totalFiles,
            string currentFileName,
            bool isPaused,
            bool isScanning)
        {
            _liveBytesDone = Math.Max(0, bytesDone);
            _liveTotalBytes = Math.Max(0, totalBytes);
            _liveSpeedMBps = isPaused || isScanning ? 0 : Math.Max(0, speedMBps);
            _liveFilesDone = Math.Max(0, filesDone);
            _liveTotalFiles = Math.Max(0, totalFiles);
            _liveIsScanning = isScanning || _liveTotalBytes <= 0;
            _liveIsPaused = isPaused;
            _liveCurrentFileName = currentFileName ?? string.Empty;

            // Percentage MUST agree with displayed bytes (no 0% while moving or 29% next to 58% of bytes)
            double computedPct = _liveTotalBytes > 0
                ? Math.Clamp((double)_liveBytesDone / _liveTotalBytes * 100.0, 0.0, 100.0)
                : 0.0;
            if (!_liveIsScanning && _liveBytesDone > 0 && computedPct < 1.0)
                computedPct = 1.0;

            LiveProgressPercent = computedPct;

            long remBytes = Math.Max(0L, _liveTotalBytes - _liveBytesDone);
            var (_, etaLbl, clockTip) = _etaTracker.Update(
                remBytes,
                _liveSpeedMBps * 1048576.0,
                _liveIsPaused,
                _liveIsScanning,
                DateTimeOffset.UtcNow);
            _liveEtaLabel = etaLbl;
            _liveEtaClockTooltip = clockTip;

            OnPropertyChanged(nameof(LiveBytesDone));
            OnPropertyChanged(nameof(LiveTotalBytes));
            OnPropertyChanged(nameof(LiveSpeedMBps));
            OnPropertyChanged(nameof(LiveIsScanning));
            OnPropertyChanged(nameof(LiveIsPaused));
            OnPropertyChanged(nameof(LiveCurrentFileName));
            OnPropertyChanged(nameof(LiveEtaLabel));
            OnPropertyChanged(nameof(LiveEtaClockTooltip));
            OnPropertyChanged(nameof(LivePercentLabel));
            OnPropertyChanged(nameof(LiveBytesSummary));
            OnPropertyChanged(nameof(LiveFactsLine));
        }

        public JobTelemetrySnapshot ToTelemetrySnapshot() => new(
            Id,
            Name,
            LivePhaseBadge,
            _liveBytesDone,
            _liveTotalBytes,
            _liveSpeedMBps,
            _liveIsPaused,
            _liveIsScanning,
            _liveFilesDone,
            _liveTotalFiles);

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

        [JsonIgnore]
        public string ConfigCompactSummary
        {
            get
            {
                if (OffloadRequest is { } o)
                {
                    string timing = o.VerificationTiming == OffloadVerificationTiming.AtEndOfTransfer ? "End verify" : "Per-clip verify";
                    string post = (o.FakeFormatBeforeEject, o.AutoEjectSource) switch
                    {
                        (true, true) => "Fake-Format + Eject",
                        (true, false) => "Fake-Format",
                        (false, true) => "Auto-Eject",
                        _ => "No post-action"
                    };
                    int rules = o.RenameRules?.FindAll(r => r.IsEnabled && !string.IsNullOrWhiteSpace(r.Pattern)).Count ?? 0;
                    return $"{o.CameraLabel} Roll {o.RollLabel}  •  {o.DestinationRoots.Count} target(s)  •  {timing}  •  {rules} rename rule(s)  •  {post}";
                }
                if (MultiPeerProfile is { } mp)
                {
                    string autoPost = mp.AutoGenerateProxies
                        ? (mp.HasAutoCloudBadge ? "Auto-Proxy + Cloud" : "Auto-Proxy")
                        : (mp.HasAutoCloudBadge ? "Auto-Cloud" : "Smart Mirror");
                    return $"{mp.PeerFolders.Count} peer(s)  •  {mp.VerificationMode}  •  {mp.ContentFilterSummary}  •  {autoPost}";
                }
                return $"{VerificationMode}  •  {ProxyMode}";
            }
        }

        [JsonIgnore]
        public string ConfigInspectorText
        {
            get
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"Type:          {OriginTypeBadge}");
                sb.AppendLine($"Project:       {(string.IsNullOrWhiteSpace(ProjectName) ? "Global / None" : ProjectName)}{(string.IsNullOrWhiteSpace(ShootDay) ? "" : $" ({ShootDay})")}");
                sb.AppendLine($"Started:       {StartedTimeLabel}  •  Status: {Status}");

                if (OffloadRequest is { } o)
                {
                    sb.AppendLine($"Source:        {o.SourcePath}");
                    if (!string.IsNullOrWhiteSpace(o.SourceHardwareSerial))
                        sb.AppendLine($"Card Serial:   {o.SourceHardwareSerial}");
                    sb.AppendLine($"Camera / Roll: {o.CameraLabel}  /  Roll {o.RollLabel}");
                    sb.AppendLine($"Folder Rule:   {o.FolderTokenTemplate}");
                    sb.AppendLine($"Destinations:  {o.DestinationRoots.Count} target(s)");
                    foreach (var d in o.DestinationRoots)
                        sb.AppendLine($"               • {d}");
                    sb.AppendLine($"Selection:     {(o.SelectedRelativePaths.Count > 0 ? $"{o.SelectedRelativePaths.Count} selected clip(s)" : "Full card")}");
                    sb.AppendLine($"Verification:  {o.VerificationMode} ({(o.VerificationTiming == OffloadVerificationTiming.AtEndOfTransfer ? "At end of transfer" : "After each clip")})");
                    sb.AppendLine($"Skip Existing: {(o.SkipExistingVerified ? "Yes (verified match)" : "No")}  •  Collision: {o.CollisionPolicy}");
                    sb.AppendLine($"Ignore Hidden: {(o.IgnoreHiddenFiles ? "Yes" : "No")}  •  Hash Retries: {o.HashRetries}");
                    int activeRules = o.RenameRules?.FindAll(r => r.IsEnabled && !string.IsNullOrWhiteSpace(r.Pattern)).Count ?? 0;
                    sb.AppendLine($"Rename Rules:  {activeRules} active");
                    if (o.RenameRules != null)
                    {
                        foreach (var r in o.RenameRules)
                        {
                            if (r.IsEnabled && !string.IsNullOrWhiteSpace(r.Pattern))
                                sb.AppendLine($"               • /{r.Pattern}/ → \"{r.Replacement}\" ({r.AppliesToLabel})");
                        }
                    }
                    sb.AppendLine($"Post-Actions:  Fake-Format={(o.FakeFormatBeforeEject ? "ON" : "OFF")}  •  Auto-Eject={(o.AutoEjectSource ? "ON" : "OFF")}");
                    if (!string.IsNullOrWhiteSpace(o.OperatorName))
                        sb.AppendLine($"Operator:      {o.OperatorName}");
                }
                else if (MultiPeerProfile is { } mp)
                {
                    sb.AppendLine($"Profile:       {mp.Name} ({(mp.IsGlobal ? "Global" : "Project")})");
                    sb.AppendLine($"Peers:         {mp.PeerFolders.Count} folder(s)");
                    foreach (var p in mp.PeerFolders)
                        sb.AppendLine($"               • {p}");
                    sb.AppendLine($"Verification:  {mp.VerificationMode}  •  Retries: {mp.HashRetries}");
                    sb.AppendLine($"Filter:        {mp.ContentFilterSummary}");
                    sb.AppendLine($"Auto-Proxy:    {(mp.AutoGenerateProxies ? "ON" : "OFF")}  •  Auto-Cloud: {(mp.HasAutoCloudBadge ? "ON" : "OFF")}");
                    if (!string.IsNullOrWhiteSpace(mp.Ignore))
                        sb.AppendLine($"Excludes:      {mp.Ignore}");
                }
                else
                {
                    sb.AppendLine($"Side A:        {SideA}");
                    sb.AppendLine($"Side B:        {SideB}");
                    sb.AppendLine($"Verification:  {VerificationMode}  •  Retries: {HashRetries}");
                    sb.AppendLine($"Filter:        {ProxyMode}");
                    if (!string.IsNullOrWhiteSpace(Ignore))
                        sb.AppendLine($"Excludes:      {Ignore}");
                }

                return sb.ToString().TrimEnd();
            }
        }
    }
}