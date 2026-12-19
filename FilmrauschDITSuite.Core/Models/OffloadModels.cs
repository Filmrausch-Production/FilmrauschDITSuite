using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FilmrauschDITSuite.Core.Models
{
    public sealed class OffloadSelectableFile : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        private string _contextFolder = string.Empty;
        private string _previewTargetPath = string.Empty;

        public string FullPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public string FileName { get; init; } = string.Empty;
        public long SizeBytes { get; init; }
        public string SizeDisplay => TransferFileRecord.FormatBytes(SizeBytes);

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                    SelectionOrContextChanged?.Invoke();
                }
            }
        }

        public string ContextFolder
        {
            get => _contextFolder;
            set
            {
                string next = value ?? string.Empty;
                if (_contextFolder != next)
                {
                    _contextFolder = next;
                    OnPropertyChanged();
                    SelectionOrContextChanged?.Invoke();
                }
            }
        }

        public string PreviewTargetPath
        {
            get => _previewTargetPath;
            set
            {
                if (_previewTargetPath != value)
                {
                    _previewTargetPath = value;
                    OnPropertyChanged();
                }
            }
        }

        public event Action? SelectionOrContextChanged;
        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class RegexRenameRule
    {
        public string RuleId { get; set; } = Guid.NewGuid().ToString("N");
        public string Pattern { get; set; } = string.Empty;
        public string Replacement { get; set; } = string.Empty;
        public bool UseRegex { get; set; } = true;
        public bool IgnoreCase { get; set; } = true;
        public bool ApplyToFiles { get; set; } = true;
        public bool ApplyToFolders { get; set; } = true;
        public bool IncludeExtension { get; set; } = false;
        public bool IsEnabled { get; set; } = true;
    }

    public class ProjectCameraMemory
    {
        public string CameraName { get; set; } = "CamA";
        public string CameraModel { get; set; } = string.Empty;
        public string FolderTokenTemplate { get; set; } = "{Project}/Day{ShootDay}/{Cam}_{Roll}";
        public string LastRollLabel { get; set; } = "000";
        /// <summary>
        /// v1.2 migration marker: true when LastRollLabel stores the last USED roll (so Next = Last + 1).
        /// Legacy v1.1 projects stored the already-incremented next roll; ComputeNextRoll() handles both seamlessly.
        /// </summary>
        public bool UsesLastCompletedRollSemantics { get; set; } = false;
        public int RollDigits { get; set; } = 3;
        public List<string> KnownCardSerials { get; set; } = new();
        public List<RegexRenameRule> RenameRules { get; set; } = new();
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public string NextRollLabel => ComputeNextRoll();

        [JsonIgnore]
        public string RollFormatDisplay => $"{Math.Clamp(RollDigits, 1, 6)} digits";

        [JsonIgnore]
        public string LinkedDrivesSummary => KnownCardSerials.Count == 0
            ? "none"
            : string.Join(", ", KnownCardSerials.Select(s => $"SN {s}"));

        public string ComputeNextRoll()
        {
            if (string.IsNullOrWhiteSpace(LastRollLabel))
                return "1".PadLeft(Math.Clamp(RollDigits, 1, 6), '0');

            return UsesLastCompletedRollSemantics
                ? OffloadTokenResolver.IncrementRollLabel(LastRollLabel)
                : LastRollLabel;
        }
    }

    public class OffloadPreset
    {
        public string PresetId { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Standard Dual-Backup Offload";
        public string? ProjectId { get; set; }
        public List<string> DestinationRoots { get; set; } = new();
        public Dictionary<string, string> DestinationVolumeSerials { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string FolderTokenTemplate { get; set; } = "{Project}/Day{ShootDay}/{Cam}_{Roll}";
        public string DefaultCamera { get; set; } = "CamA";
        public string VerificationMode { get; set; } = "xxHash3-64 (Next-Gen Ultra-Fast)";
        public bool AutoEjectSource { get; set; } = false;
        public bool DoubleVerifySource { get; set; } = false;
        public bool SkipExistingVerified { get; set; } = true;
        public OffloadCollisionPolicy CollisionPolicy { get; set; } = OffloadCollisionPolicy.AbortOnConflict;
        public int HashRetries { get; set; } = 3;

        [JsonIgnore]
        public bool IsGlobal => string.IsNullOrWhiteSpace(ProjectId);

        [JsonIgnore]
        public string SummaryText => $"{DestinationRoots.Count} target(s) • {FolderTokenTemplate} • {VerificationMode}";
    }

    public class OffloadRequest
    {
        public string CustomOffloadName { get; set; } = string.Empty;
        public string SourcePath { get; set; } = string.Empty;
        public string SourceVolumeSerial { get; set; } = string.Empty;
        public List<string> DestinationRoots { get; set; } = new();
        public Dictionary<string, string> DestinationVolumeSerials { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public string FolderTokenTemplate { get; set; } = "{Project}/Day{ShootDay}/{Cam}_{Roll}";
        public string CameraLabel { get; set; } = "CamA";
        public string CameraModel { get; set; } = string.Empty;
        public string RollLabel { get; set; } = "A001";
        public string VerificationMode { get; set; } = "xxHash3-64 (Next-Gen Ultra-Fast)";
        public bool AutoEjectSource { get; set; } = false;
        public bool FakeFormatBeforeEject { get; set; } = false;
        public bool RequireTwoTargetsForFakeFormat { get; set; } = true;
        public bool AllowSubfolderFakeFormat { get; set; } = true;
        public bool DoubleVerifySource { get; set; } = false;
        public bool SkipExistingVerified { get; set; } = true;
        public OffloadCollisionPolicy CollisionPolicy { get; set; } = OffloadCollisionPolicy.AbortOnConflict;
        public int HashRetries { get; set; } = 3;
        public List<RegexRenameRule> RenameRules { get; set; } = new();

        // Optional per-file selection & documentary context subfolder routing:
        // - Empty SelectedRelativePaths => offload ALL files on card
        // - PerFileContextFolders maps source RelativePath -> destination subfolder (e.g. "Interview_Max", "B-Roll\Factory")
        public List<string> SelectedRelativePaths { get; set; } = new();
        public Dictionary<string, string> PerFileContextFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // Project context for token resolution & history logging
        public string ProjectId { get; set; } = string.Empty;
        public string ProjectName { get; set; } = "Untitled Production";
        public int ShootDayNumber { get; set; } = 1;
        public string ShootDayName { get; set; } = string.Empty;
        public string ShootDayDisplay { get; set; } = "Day 01";
        public string ShootDateIso { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");
        public string OperatorName { get; set; } = string.Empty;

        // Post-Offload Automatic Proxy Generation (queued into Proxy Generator — paused by default)
        public bool AutoGenerateProxies { get; set; } = false;
        public OffloadProxyTargetMode AutoProxyTargetMode { get; set; } = OffloadProxyTargetMode.AllBackups;
        public List<string> AutoProxySelectedDestinationRoots { get; set; } = new();
        public string AutoProxyCustomLocationRoot { get; set; } = string.Empty;
        public List<string> AutoProxyAdditionalLocations { get; set; } = new();
        public bool AutoProxyIncludeProxySubfolder { get; set; } = true;
        public ProxyCodecPreset AutoProxyCodecPreset { get; set; } = ProxyCodecPreset.H264Editorial;
        public ProxyResolutionMode AutoProxyResolutionMode { get; set; } = ProxyResolutionMode.HD1080p;
        public int AutoProxyBitrateMbps { get; set; } = 8;
        public bool AutoProxyUseGpu { get; set; } = true;
        public string AutoProxyLutPath { get; set; } = string.Empty;
        public bool AutoProxyBurnInTimecode { get; set; } = false;
        public bool AutoProxyBurnInClipName { get; set; } = false;
        public bool AutoProxyQueueToCloud { get; set; } = false;
        public List<string> AutoProxyCloudTargetIds { get; set; } = new();

        [JsonIgnore]
        public string EffectiveJobName => !string.IsNullOrWhiteSpace(CustomOffloadName)
            ? CustomOffloadName.Trim()
            : $"Offload {CameraLabel}_{RollLabel} (1→{DestinationRoots.Count})";
    }

    public enum OffloadCollisionPolicy
    {
        /// <summary>
        /// Default safe mode: never overwrite any non-identical file on a backup target.
        /// Identical files may be verified &amp; skipped; any differing file with the same name aborts safely.
        /// </summary>
        AbortOnConflict = 0,
        /// <summary>
        /// Never overwrite: keep existing file intact and save the incoming conflicting clip as Name_dup1.ext.
        /// </summary>
        KeepBothWithSuffix = 1
    }

    public enum OffloadProxyTargetMode
    {
        AllBackups = 0,
        SelectedBackups = 1,
        CustomLocation = 2
    }

    public sealed class OffloadProxyTargetOption : INotifyPropertyChanged
    {
        private bool _isSelected = true;
        public string RootPath { get; init; } = string.Empty;
        public string DisplayLabel { get; init; } = string.Empty;
        public string LabelOrPath => !string.IsNullOrWhiteSpace(DisplayLabel) ? DisplayLabel : RootPath;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed class OffloadDestinationCheck
    {
        public string RootPath { get; init; } = string.Empty;
        public string ResolvedTargetFolder { get; init; } = string.Empty;
        public long FreeBytes { get; init; }
        public bool IsOnline { get; init; }
        public bool HasEnoughSpace { get; init; }
        public bool TargetAlreadyExists { get; init; }
        public string WarningText { get; init; } = string.Empty;

        public string StatusBadge => !IsOnline ? "OFFLINE"
            : !HasEnoughSpace ? "LOW SPACE"
            : TargetAlreadyExists ? "EXISTS"
            : "READY";

        public string StatusColor => !IsOnline || !HasEnoughSpace ? "#EF4444"
            : TargetAlreadyExists ? "#F59E0B"
            : "#10B981";

        public string FreeSpaceDisplay => IsOnline ? $"{TransferFileRecord.FormatBytes(FreeBytes)} free" : "Drive offline";
    }

    public sealed class OffloadPreFlightResult
    {
        public bool CanProceed { get; init; }
        public int SourceFileCount { get; init; }
        public long SourceTotalBytes { get; init; }
        public string ResolvedRelativeSubPath { get; init; } = string.Empty;
        public List<OffloadDestinationCheck> Destinations { get; init; } = new();
        public int ExactMatchingFilesOnTarget { get; init; }
        public int ConflictingFilesOnTarget { get; init; }
        public List<string> SampleConflictNames { get; init; } = new();
        public bool HasTargetDuplicatesOrCollisions => ExactMatchingFilesOnTarget > 0 || ConflictingFilesOnTarget > 0;
        public string ErrorMessage { get; init; } = string.Empty;

        public string SourceSummary => SourceFileCount > 0
            ? $"{SourceFileCount} file(s) • {TransferFileRecord.FormatBytes(SourceTotalBytes)}"
            : "No files scanned";
    }

    public static class OffloadTokenResolver
    {
        private static readonly char[] InvalidSegmentChars = Path.GetInvalidFileNameChars();

        public static string ResolveRelativePath(OffloadRequest request)
        {
            string template = string.IsNullOrWhiteSpace(request.FolderTokenTemplate)
                ? "{Cam}_{Roll}"
                : request.FolderTokenTemplate.Trim();

            string cardName = ExtractCardName(request.SourcePath);
            string shootDayNum = Math.Max(1, request.ShootDayNumber).ToString("D2");
            DateTime shootDate = DateTime.Now;
            if (!string.IsNullOrWhiteSpace(request.ShootDateIso) &&
                DateTime.TryParseExact(request.ShootDateIso.Trim(), "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var parsedDate))
            {
                shootDate = parsedDate;
            }
            string dateCompact = shootDate.ToString("yyyy-MM-dd");

            var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["{Project}"] = SanitizeSegment(request.ProjectName, "Project"),
                ["{ShootDay}"] = SanitizeSegment(shootDayNum, "01"),
                ["{ShootDayName}"] = SanitizeSegment(request.ShootDayName, shootDayNum),
                ["{Date}"] = SanitizeSegment(dateCompact, DateTime.Now.ToString("yyyy-MM-dd")),
                ["{yyyy}"] = shootDate.ToString("yyyy"),
                ["{year}"] = shootDate.ToString("yyyy"),
                ["{yy}"] = shootDate.ToString("yy"),
                ["{mm}"] = shootDate.ToString("MM"),
                ["{month}"] = shootDate.ToString("MM"),
                ["{dd}"] = shootDate.ToString("dd"),
                ["{day}"] = shootDate.ToString("dd"),
                ["{Cam}"] = SanitizeSegment(request.CameraLabel, "CamA"),
                ["{Roll}"] = SanitizeSegment(request.RollLabel, "R001"),
                ["{CardName}"] = SanitizeSegment(cardName, "Card"),
                ["{OffloadName}"] = SanitizeSegment(request.CustomOffloadName, $"{request.CameraLabel}_{request.RollLabel}"),
                ["{Operator}"] = SanitizeSegment(request.OperatorName, "DIT")
            };

            string resolved = template;
            foreach (var kv in tokens)
            {
                resolved = resolved.Replace(kv.Key, kv.Value, StringComparison.OrdinalIgnoreCase);
            }

            // Normalize separators & strip any path-traversal segments
            var cleanSegments = resolved
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                .Select(seg => SanitizeSegment(seg, string.Empty))
                .Where(seg => !string.IsNullOrWhiteSpace(seg) && seg != "." && seg != "..")
                .ToList();

            if (cleanSegments.Count == 0)
            {
                cleanSegments.Add(SanitizeSegment($"{request.CameraLabel}_{request.RollLabel}", "Offload"));
            }

            return Path.Combine(cleanSegments.ToArray());
        }

        public static string IncrementRollLabel(string? currentRoll)
        {
            if (string.IsNullOrWhiteSpace(currentRoll)) return "A001";
            string trimmed = currentRoll.Trim();
            var match = Regex.Match(trimmed, @"^(.*?)(\d+)$", RegexOptions.None, TimeSpan.FromMilliseconds(200));
            if (!match.Success) return trimmed + "_02";

            string prefix = match.Groups[1].Value;
            string digits = match.Groups[2].Value;
            if (int.TryParse(digits, out int num))
            {
                string nextDigits = (num + 1).ToString().PadLeft(digits.Length, '0');
                return prefix + nextDigits;
            }
            return trimmed;
        }

        private static string ExtractCardName(string? sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath)) return "Card";
            try
            {
                string full = Path.GetFullPath(sourcePath.Trim());
                string? root = Path.GetPathRoot(full);
                if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                {
                    var di = new DriveInfo(full);
                    if (di.IsReady && !string.IsNullOrWhiteSpace(di.VolumeLabel))
                        return di.VolumeLabel;
                    return full.TrimEnd('\\', ':');
                }
                return Path.GetFileName(Path.TrimEndingDirectorySeparator(full));
            }
            catch
            {
                return "Card";
            }
        }

        private static string SanitizeSegment(string? raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            var cleaned = new string(raw.Trim().Select(ch => InvalidSegmentChars.Contains(ch) ? '_' : ch).ToArray()).Trim('.', ' ');
            return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
        }
    }
}
