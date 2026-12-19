using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    public sealed class SlotHardwareIdHistoryEntry
    {
        public string PreviousHardwareId { get; set; } = string.Empty;
        public string PreviousLabel { get; set; } = string.Empty;
        public string NewHardwareId { get; set; } = string.Empty;
        public string NewLabel { get; set; } = string.Empty;
        public string ChangedByDeviceId { get; set; } = string.Empty;
        public DateTime ChangedUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Protected project backup target slot identified by physical Hardware ID (not drive letter).
    /// Spec C7 &amp; D7: Locked to HardwareId; imports/sync/normal editing never overwrite it.
    /// </summary>
    public sealed class ProjectBackupSlot
    {
        public string SlotId { get; set; } = Guid.NewGuid().ToString("N");
        public int SlotIndex { get; set; } = 1;
        public string Label { get; set; } = "Backup Drive";
        public string HardwareId { get; set; } = string.Empty;
        /// <summary>
        /// Drive-letter-independent relative path inside the volume (e.g. "\FELDBERG FILM\FOOTAGE").
        /// </summary>
        public string RelativeFolderPath { get; set; } = string.Empty;
        public List<SlotHardwareIdHistoryEntry> HardwareIdHistory { get; set; } = new();

        [JsonIgnore]
        public string ShortHardwareId => string.IsNullOrWhiteSpace(HardwareId)
            ? "UNBOUND"
            : (HardwareId.Length > 6 ? "…" + HardwareId[^4..] : HardwareId);

        [JsonIgnore]
        public string SlotTitle => $"SLOT {SlotIndex}  {Label}";
    }

    /// <summary>
    /// Local-only slot override stored in %LocalAppData%\FilmrauschDITSuite\local_slot_mappings.json.
    /// NEVER stored inside DitProject, NEVER uploaded, NEVER part of any share or delta (Spec D7).
    /// </summary>
    public sealed class LocalSlotMapping
    {
        public string ProjectId { get; set; } = string.Empty;
        public string SlotId { get; set; } = string.Empty;
        public string LocalRootPath { get; set; } = string.Empty;
        public string MappedVolumeLabel { get; set; } = string.Empty;
        public string MappedHardwareId { get; set; } = string.Empty;
        public DateTime MappedUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Difference-only offload preset belonging to a project (Spec C3 &amp; C6, Boards 03b &amp; 06).
    /// Stores ONLY fields that differ from the project defaults so future project edits flow through.
    /// </summary>
    public sealed class ProjectOffloadPreset
    {
        public string PresetId { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "Custom Preset";
        public List<string> LinkedDriveSerials { get; set; } = new();
        public List<string> LinkedCameraNames { get; set; } = new();
        public bool AutoStartOnRecognition { get; set; } = false;

        // Nullable diff overrides (null == inherit from project!)
        public List<string>? OverrideDestinationRoots { get; set; }
        public string? FolderTokenTemplate { get; set; }
        public List<RegexRenameRule>? RenameRules { get; set; }
        public string? ChecksumAlgorithm { get; set; }
        public OffloadVerificationTiming? VerificationTiming { get; set; }
        public bool? SkipExistingVerified { get; set; }
        public bool? IgnoreHiddenFiles { get; set; }
        public bool? AutoGenerateProxies { get; set; }
        public bool? AutoEjectSource { get; set; }
        public bool? FakeFormatBeforeEject { get; set; }

        [JsonIgnore]
        public List<string> DifferenceChips
        {
            get
            {
                var chips = new List<string>();
                if (OverrideDestinationRoots != null) chips.Add($"Targets: {OverrideDestinationRoots.Count}");
                if (FolderTokenTemplate != null) chips.Add("Custom folder structure");
                if (RenameRules != null) chips.Add($"Rename rules ({RenameRules.Count})");
                if (ChecksumAlgorithm != null) chips.Add(ChecksumAlgorithm.Split(' ')[0]);
                if (VerificationTiming != null) chips.Add(VerificationTiming == OffloadVerificationTiming.AfterEachClip ? "Verify: per clip" : "Verify: end of transfer");
                if (SkipExistingVerified != null) chips.Add(SkipExistingVerified.Value ? "Skip existing" : "No skip existing");
                if (IgnoreHiddenFiles != null) chips.Add(IgnoreHiddenFiles.Value ? "Ignore hidden" : "Include hidden");
                if (AutoGenerateProxies != null) chips.Add(AutoGenerateProxies.Value ? "Auto-Proxy on" : "Proxy off");
                if (AutoEjectSource != null) chips.Add(AutoEjectSource.Value ? "Auto-Eject on" : "Auto-Eject off");
                if (FakeFormatBeforeEject != null) chips.Add(FakeFormatBeforeEject.Value ? "Fake-Format on" : "No Fake-Format");
                return chips;
            }
        }

        [JsonIgnore]
        public string RecognitionSummary
        {
            get
            {
                var parts = new List<string>();
                foreach (var s in LinkedDriveSerials) parts.Add($"SN {s}");
                foreach (var c in LinkedCameraNames) parts.Add($"cam {c}");
                return parts.Count == 0 ? "not linked" : string.Join(" • ", parts);
            }
        }

        [JsonIgnore]
        public string SummaryLine => $"{DifferenceChips.Count} difference(s) • {RecognitionSummary}";
    }

    public enum ShareRole
    {
        ReadOnly = 0,
        Editor = 1,
        Owner = 2
    }

    public enum ShareIncomingPolicy
    {
        AskMeFirst = 0,
        ApplyAutomatically = 1
    }

    public enum ShareSyncState
    {
        NotShared = 0,
        Live = 1,
        Syncing = 2,
        UpdateWaiting = 3,
        Conflict = 4,
        Offline = 5,
        NotVerified = 6
    }

    public sealed class ProjectShareState
    {
        public string ShareId { get; set; } = string.Empty;
        public string ServerBaseUrl { get; set; } = "https://dit.filmrausch-production.com";
        public int CurrentVersion { get; set; } = 1;
        public int KeyEpoch { get; set; } = 1;
        public ShareRole LocalRole { get; set; } = ShareRole.Owner;
        public ShareRole DefaultImportRole { get; set; } = ShareRole.Editor;
        public bool HasExtraPassword { get; set; } = false;
        public DateTime? ExpiresUtc { get; set; }
        public bool LiveSyncEnabled { get; set; } = true;
        public ShareIncomingPolicy IncomingPolicy { get; set; } = ShareIncomingPolicy.AskMeFirst;
        public bool IncludeOwnCardSerialsInPresets { get; set; } = false;
        public DateTime? LastSyncedUtc { get; set; }
        public string LastAuthorDeviceId { get; set; } = string.Empty;

        /// <summary>
        /// Encrypted inside the project payload (never sent in plaintext to server):
        /// maps DeviceId -> optional user-chosen alias (defaults to anonymous e.g. "Device ab12").
        /// </summary>
        public Dictionary<string, string> DeviceAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
