using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public enum ProxyOutputLocationMode
    {
        /// <summary>
        /// Places proxies in &lt;ClipFolder&gt;\Proxy\&lt;ClipName&gt;.&lt;ext&gt; (DaVinci Resolve automatic relink convention).
        /// </summary>
        BesideOriginalsProxySubfolder = 0,

        /// <summary>
        /// Mirrors the source relative folder structure into a dedicated output root without copying originals,
        /// so proxies never live beside camera originals.
        /// </summary>
        DedicatedProxyRootMirrored = 1
    }

    public enum ProxyCodecPreset
    {
        H264Editorial = 0,
        H265Compact = 1,
        ProRes422Proxy = 2,
        DnxhrLb = 3
    }

    public enum ProxyResolutionMode
    {
        HD1080p = 0,
        HD720p = 1,
        HalfSource = 2,
        QuarterSource = 3
    }

    public enum ProxyJobStatus
    {
        Queued = 0,
        Transcoding = 1,
        Completed = 2,
        Skipped = 3,
        Failed = 4,
        Cancelled = 5
    }

    public sealed class ProxyWatchFolder
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Proxy Watch Folder";
        public string? ProjectId { get; set; }
        public string SourceFolderPath { get; set; } = string.Empty;

        public ProxyOutputLocationMode OutputMode { get; set; } = ProxyOutputLocationMode.BesideOriginalsProxySubfolder;
        public string CustomOutputRoot { get; set; } = string.Empty;
        public bool IncludeProxySubfolderInMirror { get; set; } = true;

        public ProxyCodecPreset CodecPreset { get; set; } = ProxyCodecPreset.H264Editorial;
        public ProxyResolutionMode ResolutionMode { get; set; } = ProxyResolutionMode.HD1080p;
        public int BitrateMbps { get; set; } = 8;

        public bool UseHardwareAcceleration { get; set; } = true;
        public string LutCubePath { get; set; } = string.Empty;
        public bool BurnInTimecode { get; set; } = false;
        public bool BurnInClipName { get; set; } = false;

        public bool AutoWatch { get; set; } = true;
        public bool AutoQueueToCloudDelivery { get; set; } = false;
        public System.Collections.Generic.List<string> AutoCloudTargetIds { get; set; } = new();
        public string AutoCloudCustomSubFolder { get; set; } = string.Empty;

        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime? LastScanUtc { get; set; }

        [JsonIgnore]
        public bool IsSourceOnline => !string.IsNullOrWhiteSpace(SourceFolderPath) && Directory.Exists(SourceFolderPath);

        [JsonIgnore]
        public string ScopeBadge => string.IsNullOrWhiteSpace(ProjectId) ? "GLOBAL" : "PROJECT";

        [JsonIgnore]
        public string WatchToggleText => AutoWatch ? "Watch: ON" : "Watch: OFF";

        [JsonIgnore]
        public string PresetSummary
        {
            get
            {
                string codec = CodecPreset switch
                {
                    ProxyCodecPreset.H264Editorial => $"H.264 ({BitrateMbps} Mbps)",
                    ProxyCodecPreset.H265Compact => $"H.265 ({BitrateMbps} Mbps)",
                    ProxyCodecPreset.ProRes422Proxy => "ProRes 422 Proxy",
                    ProxyCodecPreset.DnxhrLb => "DNxHR LB",
                    _ => "H.264"
                };
                string res = ResolutionMode switch
                {
                    ProxyResolutionMode.HD1080p => "1080p",
                    ProxyResolutionMode.HD720p => "720p",
                    ProxyResolutionMode.HalfSource => "Half Res",
                    ProxyResolutionMode.QuarterSource => "Quarter Res",
                    _ => "1080p"
                };
                string extras = "";
                if (!string.IsNullOrWhiteSpace(LutCubePath)) extras += " + LUT";
                if (BurnInTimecode || BurnInClipName) extras += " + Burn-In";
                if (AutoQueueToCloudDelivery) extras += " + Cloud";
                return $"{codec} • {res}{extras}";
            }
        }

        [JsonIgnore]
        public string OutputSummary => OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored
            ? (IncludeProxySubfolderInMirror
                ? $"Dedicated Mirror -> {CustomOutputRoot} (with \\Proxy\\)"
                : $"Dedicated Mirror -> {CustomOutputRoot} (direct)")
            : "Beside Originals (<ClipFolder>\\Proxy\\)";

        public static string GetOutputExtension(ProxyCodecPreset preset) => preset switch
        {
            ProxyCodecPreset.H264Editorial => ".mp4",
            ProxyCodecPreset.H265Compact => ".mp4",
            ProxyCodecPreset.ProRes422Proxy => ".mov",
            ProxyCodecPreset.DnxhrLb => ".mov",
            _ => ".mp4"
        };

        /// <summary>
        /// Computes the exact proxy output path for a given source video clip under this watch folder configuration.
        /// Guarantees that in DedicatedProxyRootMirrored mode, proxies are placed strictly inside CustomOutputRoot
        /// mirroring the relative folder tree without touching the source directory.
        /// </summary>
        public string ResolveProxyOutputPath(string sourceClipPath, string? sourceRootOverride = null)
        {
            string fullClip = Path.GetFullPath(sourceClipPath);
            string clipDir = Path.GetDirectoryName(fullClip) ?? string.Empty;
            string clipStem = Path.GetFileNameWithoutExtension(fullClip);
            string ext = GetOutputExtension(CodecPreset);
            string fileName = clipStem + ext;

            if (OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored &&
                !string.IsNullOrWhiteSpace(CustomOutputRoot))
            {
                string root = !string.IsNullOrWhiteSpace(sourceRootOverride)
                    ? Path.GetFullPath(sourceRootOverride)
                    : (!string.IsNullOrWhiteSpace(SourceFolderPath) ? Path.GetFullPath(SourceFolderPath) : clipDir);

                string relDir = string.Empty;
                try
                {
                    if (!string.IsNullOrWhiteSpace(root))
                    {
                        string normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                        string rootWithSep = normRoot.EndsWith(Path.DirectorySeparatorChar)
                            ? normRoot
                            : normRoot + Path.DirectorySeparatorChar;
                        string normClipDir = Path.TrimEndingDirectorySeparator(clipDir);

                        if (string.Equals(normClipDir, normRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            relDir = string.Empty;
                        }
                        else if (clipDir.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                        {
                            relDir = Path.GetRelativePath(normRoot, clipDir);
                            if (relDir == "." || relDir.StartsWith("..", StringComparison.Ordinal))
                                relDir = string.Empty;
                        }
                    }
                }
                catch
                {
                    relDir = string.Empty;
                }

                string normOutRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(CustomOutputRoot));
                string outRootWithSep = normOutRoot.EndsWith(Path.DirectorySeparatorChar)
                    ? normOutRoot
                    : normOutRoot + Path.DirectorySeparatorChar;

                string destDir = string.IsNullOrEmpty(relDir)
                    ? normOutRoot
                    : Path.GetFullPath(Path.Combine(normOutRoot, relDir));

                if (!string.Equals(destDir, normOutRoot, StringComparison.OrdinalIgnoreCase) &&
                    !destDir.StartsWith(outRootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    destDir = normOutRoot;
                }

                if (IncludeProxySubfolderInMirror)
                {
                    destDir = Path.Combine(destDir, "Proxy");
                }

                string candidateOut = Path.Combine(destDir, fileName);
                // Hard safety guarantee: NEVER allow resolved proxy path to equal the camera original path!
                if (string.Equals(candidateOut, fullClip, StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine(clipDir, "Proxy", fileName);
                }
                return candidateOut;
            }

            // Default: Beside Originals in <ClipFolder>\Proxy\<ClipName>.<ext>
            return Path.Combine(clipDir, "Proxy", fileName);
        }
    }

    public sealed class ProxyJobItem : INotifyPropertyChanged
    {
        private ProxyJobStatus _status = ProxyJobStatus.Queued;
        private double _progressPercent;
        private double _currentFps;
        private string _statusDetail = "Queued";
        private string _encoderUsed = string.Empty;
        private long _outputSizeBytes;
        private DateTime? _completedUtc;
        private DateTime? _startedUtc;
        private TimeSpan? _estimatedRemaining;
        private readonly FilmrauschDITSuite.Core.Engine.EtaEstimator _etaEstimator = new(0.25);

        public string JobId { get; init; } = Guid.NewGuid().ToString("N");
        public string WatchFolderId { get; init; } = string.Empty;
        public string WatchFolderName { get; init; } = "Manual";
        public string SourcePath { get; init; } = string.Empty;
        public string OutputPath { get; init; } = string.Empty;
        /// <summary>
        /// Optional additional destination paths (e.g. secondary backup drives on multi-target offload)
        /// where the finished proxy is mirrored immediately after a single transcode pass.
        /// </summary>
        public System.Collections.Generic.List<string> AdditionalMirrorOutputPaths { get; init; } = new();
        /// <summary>
        /// Optional exact project-relative cloud path (forward slashes, e.g.
        /// "Dreharbeiten/261218_StudioA/A_BM4KFR001/Proxy/A_BM4KFR001_C001.mp4") so Cloud Delivery
        /// mirrors the local project folder structure 1:1 online.
        /// </summary>
        public string ProjectRelativeCloudPath { get; init; } = string.Empty;
        public string SourceFileName => Path.GetFileName(SourcePath);
        public string OutputFileName => Path.GetFileName(OutputPath);
        public ProxyWatchFolder SettingsSnapshot { get; init; } = new();
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;

        public ProxyJobStatus Status
        {
            get => _status;
            set
            {
                if (_status == value) return;
                _status = value;
                if (value == ProxyJobStatus.Transcoding)
                {
                    _startedUtc = DateTime.UtcNow;
                    _etaEstimator.Reset();
                    _estimatedRemaining = null;
                }
                else if (value != ProxyJobStatus.Queued)
                {
                    _estimatedRemaining = null;
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusColor));
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(EstimatedRemaining));
                OnPropertyChanged(nameof(EtaDisplay));
                OnPropertyChanged(nameof(ProgressDisplay));
            }
        }

        public double ProgressPercent
        {
            get => _progressPercent;
            set
            {
                double clamped = Math.Clamp(value, 0, 100);
                if (Math.Abs(_progressPercent - clamped) < 0.05) return;
                _progressPercent = clamped;
                if (_status == ProxyJobStatus.Transcoding && _startedUtc.HasValue && clamped > 0.5 && clamped < 98.5)
                {
                    _estimatedRemaining = _etaEstimator.UpdateAndEstimate(clamped, 100.0, DateTime.UtcNow - _startedUtc.Value);
                    OnPropertyChanged(nameof(EstimatedRemaining));
                    OnPropertyChanged(nameof(EtaDisplay));
                }
                else if (clamped >= 98.5)
                {
                    _estimatedRemaining = null;
                    OnPropertyChanged(nameof(EstimatedRemaining));
                    OnPropertyChanged(nameof(EtaDisplay));
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressDisplay));
            }
        }

        public double CurrentFps
        {
            get => _currentFps;
            set
            {
                if (Math.Abs(_currentFps - value) < 0.1) return;
                _currentFps = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressDisplay));
            }
        }

        public string StatusDetail
        {
            get => _statusDetail;
            set
            {
                if (_statusDetail == value) return;
                _statusDetail = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressDisplay));
            }
        }

        public string EncoderUsed
        {
            get => _encoderUsed;
            set
            {
                if (_encoderUsed == value) return;
                _encoderUsed = value;
                OnPropertyChanged();
            }
        }

        public long OutputSizeBytes
        {
            get => _outputSizeBytes;
            set
            {
                if (_outputSizeBytes == value) return;
                _outputSizeBytes = value;
                OnPropertyChanged();
            }
        }

        public DateTime? CompletedUtc
        {
            get => _completedUtc;
            set
            {
                if (_completedUtc == value) return;
                _completedUtc = value;
                OnPropertyChanged();
            }
        }

        [JsonIgnore]
        public bool IsActive => Status == ProxyJobStatus.Queued || Status == ProxyJobStatus.Transcoding;

        [JsonIgnore]
        public string StatusLabel => Status switch
        {
            ProxyJobStatus.Queued => "QUEUED",
            ProxyJobStatus.Transcoding => "ENCODING",
            ProxyJobStatus.Completed => "DONE",
            ProxyJobStatus.Skipped => "SKIPPED",
            ProxyJobStatus.Failed => "FAILED",
            ProxyJobStatus.Cancelled => "CANCELLED",
            _ => "QUEUED"
        };

        [JsonIgnore]
        public string StatusColor => Status switch
        {
            ProxyJobStatus.Transcoding => "#DFCA9B",
            ProxyJobStatus.Completed => "#10B981",
            ProxyJobStatus.Skipped => "#9EC3E8",
            ProxyJobStatus.Failed => "#EF4444",
            ProxyJobStatus.Cancelled => "#F59E0B",
            _ => "#71717A"
        };

        [JsonIgnore]
        public TimeSpan? EstimatedRemaining => _estimatedRemaining;

        [JsonIgnore]
        public string EtaDisplay => _estimatedRemaining.HasValue
            ? FilmrauschDITSuite.Core.Engine.EtaEstimator.FormatEta(_estimatedRemaining)
            : string.Empty;

        [JsonIgnore]
        public string ProgressDisplay
        {
            get
            {
                if (Status != ProxyJobStatus.Transcoding) return StatusDetail;
                string etaSuffix = !string.IsNullOrEmpty(EtaDisplay) ? $" • {EtaDisplay}" : string.Empty;
                if (CurrentFps > 0.1)
                    return $"{ProgressPercent:F0}% • {CurrentFps:F1} fps{etaSuffix}";
                return !string.IsNullOrWhiteSpace(StatusDetail)
                    ? $"{ProgressPercent:F0}% • {StatusDetail}{etaSuffix}"
                    : $"{ProgressPercent:F0}%{etaSuffix}";
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class ProxyDecoderCapabilities
    {
        public bool HasFfmpeg { get; init; }
        public string FfmpegPath { get; init; } = string.Empty;
        public string PreferredH264GpuEncoder { get; init; } = string.Empty; // h264_nvenc, h264_qsv, h264_amf, or empty
        public string PreferredHevcGpuEncoder { get; init; } = string.Empty; // hevc_nvenc, hevc_qsv, hevc_amf, or empty
        public string GpuSummary { get; init; } = "CPU (libx264)";

        public bool HasBrawDll { get; init; }
        public string BrawDllPath { get; init; } = string.Empty;

        public bool HasArriArtCmd { get; init; }
        public string ArriArtCmdPath { get; init; } = string.Empty;

        public bool HasRedline { get; init; }
        public string RedlinePath { get; init; } = string.Empty;
    }
}
