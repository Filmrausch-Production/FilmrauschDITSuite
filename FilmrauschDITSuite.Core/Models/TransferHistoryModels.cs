using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public class TransferFileRecord
    {
        public string FileName { get; set; } = string.Empty;
        public string? OriginalFileName { get; set; }
        public string RelativePath { get; set; } = string.Empty;
        public string ActionKind { get; set; } = "Copied"; // Copied | Updated | Moved | Deleted | SkippedLocked | Failed
        public long SizeBytes { get; set; }
        public string SourcePath { get; set; } = string.Empty;
        public List<string> DestinationPaths { get; set; } = new();
        public string HashAlgorithm { get; set; } = string.Empty;
        public string HashValue { get; set; } = string.Empty;
        public string Status { get; set; } = "Verified";
        public string? ErrorDetail { get; set; }

        // Optional video clip metadata (populated on-demand or during transfer via ffprobe)
        public bool IsVideoClip { get; set; }
        public string Framerate { get; set; } = string.Empty;
        public string TimeCode { get; set; } = string.Empty;
        public string Dimensions { get; set; } = string.Empty;
        public string Codec { get; set; } = string.Empty;
        public string Duration { get; set; } = string.Empty;
        public double DurationSeconds { get; set; }

        [JsonIgnore]
        public bool IsVerified =>
            (string.Equals(Status, "Verified", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(Status, "VerifiedExisting", StringComparison.OrdinalIgnoreCase)) &&
            !string.Equals(ActionKind, "Deleted", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ActionKind, "Failed", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ActionKind, "SkippedLocked", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Section 11 &amp; 12: One consistent, non-contradictory state per file across PDF, CSV, History &amp; Drawer.
        /// </summary>
        [JsonIgnore]
        public string NormalizedState
        {
            get
            {
                if (string.Equals(Status, "Incomplete", StringComparison.OrdinalIgnoreCase))
                    return "Incomplete";
                if (string.Equals(ActionKind, "Failed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Status, "Failed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Status, "HashMismatch", StringComparison.OrdinalIgnoreCase))
                    return "Failed";
                if (string.Equals(ActionKind, "SkippedLocked", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Status, "Skipped", StringComparison.OrdinalIgnoreCase))
                    return "Skipped";
                if (string.Equals(ActionKind, "Deleted", StringComparison.OrdinalIgnoreCase))
                    return "Deleted";
                if (string.Equals(ActionKind, "Moved", StringComparison.OrdinalIgnoreCase))
                    return "Moved";
                if (string.Equals(Status, "Copied (unverified)", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Status, "Unverified", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Status, "Copied, not verified", StringComparison.OrdinalIgnoreCase))
                    return "Copied (unverified)";
                if (IsVerified)
                    return "Verified";
                return string.IsNullOrWhiteSpace(Status) ? "Copied (unverified)" : Status;
            }
        }

        [JsonIgnore]
        public string FormattedSize => FormatBytes(SizeBytes);

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 B";
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024.0; u++; }
            return u == 0 ? $"{v:F0} {units[u]}" : $"{v:F1} {units[u]}";
        }
    }

    public class TransferRecord : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string RecordId { get; set; } = Guid.NewGuid().ToString("N");
        public string JobType { get; set; } = "Multi-Folder Sync"; // "Offload" | "Multi-Folder Sync"
        public string JobName { get; set; } = string.Empty;
        public string ProfileId { get; set; } = string.Empty;
        public string Status { get; set; } = "Completed"; // "Completed" | "Partial" | "Failed" | "Cancelled"
        public string CancellationPhase { get; set; } = string.Empty; // e.g., "stopped while copying" | "stopped while verifying"

        [JsonIgnore]
        public int VerifiedFilesCount => Files.Count > 0
            ? Files.Count(f => f.IsVerified)
            : (string.Equals(Status, "Completed", StringComparison.OrdinalIgnoreCase) ? FilesCopied + FilesUpdated : 0);

        [JsonIgnore]
        public int UnverifiedFilesCount => Files.Count(f =>
            string.Equals(f.NormalizedState, "Copied (unverified)", StringComparison.OrdinalIgnoreCase));

        [JsonIgnore]
        public int IncompleteFilesCount => Files.Count(f =>
            string.Equals(f.NormalizedState, "Incomplete", StringComparison.OrdinalIgnoreCase));

        [JsonIgnore]
        public bool HasUnverifiedFiles => UnverifiedFilesCount > 0;

        [JsonIgnore]
        public bool CanResume =>
            string.Equals(Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Status, "Partial", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public long EffectiveTotalBytesTransferred => TotalBytesTransferred > 0
            ? TotalBytesTransferred
            : Files.Where(f => f.ActionKind is "Copied" or "Updated" &&
                               !string.Equals(f.NormalizedState, "Incomplete", StringComparison.OrdinalIgnoreCase))
                   .Sum(f => Math.Max(0L, f.SizeBytes));

        [JsonIgnore]
        public string StatusWithPhaseDisplay =>
            string.Equals(Status, "Cancelled", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(CancellationPhase)
                ? $"Cancelled ({CancellationPhase})"
                : Status;

        // Frozen Project & Shoot Day metadata snapshot at the moment of transfer
        public string ProjectId { get; set; } = string.Empty;
        public string ProjectName { get; set; } = "Global";
        public int ShootDayNumber { get; set; } = 1;
        public string ShootDayDateIso { get; set; } = DateTime.Now.ToString("yyyy-MM-dd");
        public string ProductionCompany { get; set; } = string.Empty;
        public string Client { get; set; } = string.Empty;
        public string Director { get; set; } = string.Empty;
        public string Cinematographer { get; set; } = string.Empty;
        public string DitOperator { get; set; } = string.Empty;
        public string CustomLogoPath { get; set; } = string.Empty;

        // Timing & throughput
        public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
        public DateTime CompletedUtc { get; set; } = DateTime.UtcNow;
        public double DurationSeconds { get; set; }
        public long TotalBytesTransferred { get; set; }
        public double AverageSpeedMBps { get; set; }

        // Verification & counts
        public string VerificationMode { get; set; } = string.Empty;
        public int FilesCopied { get; set; }
        public int FilesUpdated { get; set; }
        public int FilesMoved { get; set; }
        public int FilesDeleted { get; set; }
        public int FilesSkippedLocked { get; set; }
        public int FilesFailed { get; set; }
        public int TotalHashRetries { get; set; }

        public List<string> Locations { get; set; } = new();
        public List<string> MhlPaths { get; set; } = new();
        public List<string> PostOffloadNotes { get; set; } = new();
        public List<TransferFileRecord> Files { get; set; } = new();

        // Night-shoot-safe Archive tracking:
        // Auto-archives ONLY when from a previous day/date AND already summarized in a PDF report,
        // unless manually overridden by the DIT (true = force Archive, false = force Active).
        public bool IsExportedInSummary { get; set; } = false;
        public DateTime? ExportedUtc { get; set; }
        public bool? ManualArchiveOverride { get; set; }

        [JsonIgnore]
        public string ExportedStatusLabel => IsExportedInSummary ? "PDF ✓" : "NOT IN PDF";

        [JsonIgnore]
        public string ExportedStatusColor => IsExportedInSummary ? "#10B981" : "#F59E0B";

        private bool _isSelected = true;
        [JsonIgnore]
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        [JsonIgnore]
        public string ShootDayLabel => string.IsNullOrEmpty(ProjectId) ? "Global" : $"Day {ShootDayNumber:D2}";

        [JsonIgnore]
        public string DateDisplay
        {
            get
            {
                if (DateOnly.TryParseExact(ShootDayDateIso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    return d.ToString("dd.MM.yyyy");
                return StartedUtc.ToLocalTime().ToString("dd.MM.yyyy");
            }
        }

        [JsonIgnore]
        public string ShootDayFilterKey => string.IsNullOrEmpty(ProjectId)
            ? $"Global ({DateDisplay})"
            : $"Day {ShootDayNumber:D2} • {DateDisplay}";

        [JsonIgnore]
        public string TimeRangeDisplay
        {
            get
            {
                var start = StartedUtc.ToLocalTime();
                var end = CompletedUtc.ToLocalTime();
                var dur = TimeSpan.FromSeconds(Math.Max(0, DurationSeconds));
                string durText = dur.TotalHours >= 1 ? dur.ToString(@"hh\:mm\:ss") : dur.ToString(@"mm\:ss");
                return $"{start:HH:mm:ss} – {end:HH:mm:ss} ({durText})";
            }
        }

        [JsonIgnore]
        public string TotalSizeDisplay => TransferFileRecord.FormatBytes(EffectiveTotalBytesTransferred);

        [JsonIgnore]
        public string SpeedDisplay => AverageSpeedMBps > 0.05 ? $"{AverageSpeedMBps:F1} MB/s" : "—";

        [JsonIgnore]
        public string StatusBadgeColor => Status switch
        {
            "Completed" => "#10B981",
            "Partial" => "#F59E0B",
            "Cancelled" => "#94A3B8",
            _ => "#EF4444"
        };

        [JsonIgnore]
        public bool HasFileChanges =>
            FilesCopied > 0 || FilesUpdated > 0 || FilesMoved > 0 ||
            FilesDeleted > 0 || FilesSkippedLocked > 0 || FilesFailed > 0 ||
            Files.Count > 0;

        [JsonIgnore]
        public string SummaryCountsText
        {
            get
            {
                var parts = new List<string>();
                if (FilesCopied > 0) parts.Add($"{FilesCopied} copied");
                if (FilesUpdated > 0) parts.Add($"{FilesUpdated} updated");
                if (FilesMoved > 0) parts.Add($"{FilesMoved} moved");
                if (FilesDeleted > 0) parts.Add($"{FilesDeleted} deleted");
                if (FilesSkippedLocked > 0) parts.Add($"{FilesSkippedLocked} locked/skipped");
                if (FilesFailed > 0) parts.Add($"{FilesFailed} failed");
                return parts.Count > 0 ? string.Join("  •  ", parts) : "Verified in sync (0 file changes)";
            }
        }

        [JsonIgnore]
        public string LocationsSummary => Locations.Count > 0
            ? string.Join("  ⇄  ", Locations)
            : string.Empty;
    }
}
