using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Sharing
{
    /// <summary>
    /// Strict whitelist of project configuration fields that MAY be encrypted and shared (Spec D5).
    /// NEVER contains footage, drive letters, local paths, LocalSlotMappings, CustomLogoPath,
    /// cloud tokens, OS usernames, or PC hostnames.
    /// </summary>
    public sealed class SharedProjectPayload
    {
        public string ProjectId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int ShootDayNumber { get; set; } = 1;
        public string LastShootDateIso { get; set; } = string.Empty;
        public Dictionary<int, string> ShootDayDates { get; set; } = new();
        public Dictionary<int, string> ShootDayNames { get; set; } = new();
        public string ProductionCompany { get; set; } = string.Empty;
        public string Client { get; set; } = string.Empty;
        public string Director { get; set; } = string.Empty;
        public string Cinematographer { get; set; } = string.Empty;
        public string DitOperator { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;

        // Offload & naming config
        public string OffloadFolderTemplate { get; set; } = string.Empty;
        public List<RegexRenameRule> OffloadRenameRules { get; set; } = new();
        public string OffloadVerificationMode { get; set; } = string.Empty;
        public OffloadVerificationTiming OffloadVerifyTiming { get; set; } = OffloadVerificationTiming.AtEndOfTransfer;
        public bool OffloadSkipExistingVerified { get; set; } = true;
        public bool OffloadIgnoreHiddenFiles { get; set; } = true;
        public List<string> OffloadHiddenIgnorePatterns { get; set; } = new();
        public bool OffloadDoubleVerifySource { get; set; }
        public bool OffloadAutoEjectSource { get; set; }
        public bool OffloadFakeFormatBeforeEject { get; set; }
        public bool OffloadRequireTwoTargetsForFakeFormat { get; set; } = true;
        public bool OffloadAllowSubfolderFakeFormat { get; set; } = true;

        // Auto-proxy settings (no local paths or cloud tokens!)
        public bool OffloadAutoGenerateProxies { get; set; }
        public ProxyCodecPreset OffloadAutoProxyCodecPreset { get; set; }
        public ProxyResolutionMode OffloadAutoProxyResolution { get; set; }
        public int OffloadAutoProxyBitrateMbps { get; set; } = 8;
        public bool OffloadAutoProxyBurnInTimecode { get; set; }
        public bool OffloadAutoProxyBurnInClipName { get; set; }

        // Cameras, presets & protected hardware-ID backup slots
        public List<ProjectCameraMemory> Cameras { get; set; } = new();
        public List<ProjectOffloadPreset> DiffPresets { get; set; } = new();
        public List<ProjectBackupSlot> BackupSlots { get; set; } = new();

        // Encrypted optional device aliases (DeviceId -> user-chosen alias; never OS username/hostname)
        public Dictionary<string, string> DeviceAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class ProjectFieldChange
    {
        public string FieldKey { get; set; } = string.Empty;
        public string DisplayLabel { get; set; } = string.Empty;
        public string OldSummary { get; set; } = string.Empty;
        public string NewSummary { get; set; } = string.Empty;
        public bool IsSlotHardwareIdChange { get; set; }
    }

    public sealed class ProjectSyncConflict
    {
        public string FieldKey { get; set; } = string.Empty;
        public string DisplayLabel { get; set; } = string.Empty;
        public string LocalValueSummary { get; set; } = string.Empty;
        public string RemoteValueSummary { get; set; } = string.Empty;
        public bool UseRemote { get; set; } = false;
    }

    public sealed class ProjectMergeResult
    {
        public SharedProjectPayload MergedPayload { get; init; } = new();
        public List<ProjectFieldChange> AppliedChanges { get; init; } = new();
        public List<ProjectSyncConflict> Conflicts { get; init; } = new();
        public bool ContainsSlotHardwareIdChange { get; set; }
        public bool HasConflicts => Conflicts.Count > 0;
    }

    public static class ProjectDeltaEngine
    {
        private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

        /// <summary>
        /// Extracts ONLY share-safe project configuration (Spec D5).
        /// Strips local paths, drive letters, logo paths, cloud sign-ins, and (by default) personal card serials.
        /// </summary>
        public static SharedProjectPayload ExtractSharedPayload(DitProject project, bool includeOwnCardSerials = false)
        {
            project.EnsureV12Migrated();
            return new SharedProjectPayload
            {
                ProjectId = project.ProjectId,
                Name = project.Name,
                ShootDayNumber = project.ShootDayNumber,
                LastShootDateIso = project.LastShootDateIso,
                ShootDayDates = new Dictionary<int, string>(project.ShootDayDates),
                ShootDayNames = new Dictionary<int, string>(project.ShootDayNames),
                ProductionCompany = project.ProductionCompany,
                Client = project.Client,
                Director = project.Director,
                Cinematographer = project.Cinematographer,
                DitOperator = project.DitOperator,
                Notes = project.Notes,
                OffloadFolderTemplate = project.OffloadFolderTemplate,
                OffloadRenameRules = project.OffloadRenameRules.Select(r => new RegexRenameRule
                {
                    RuleId = r.RuleId, Pattern = r.Pattern, Replacement = r.Replacement,
                    UseRegex = r.UseRegex, IgnoreCase = r.IgnoreCase, ApplyToFiles = r.ApplyToFiles,
                    ApplyToFolders = r.ApplyToFolders, IncludeExtension = r.IncludeExtension, IsEnabled = r.IsEnabled
                }).ToList(),
                OffloadVerificationMode = project.OffloadVerificationMode,
                OffloadVerifyTiming = project.OffloadVerifyTiming,
                OffloadSkipExistingVerified = project.OffloadSkipExistingVerified,
                OffloadIgnoreHiddenFiles = project.OffloadIgnoreHiddenFiles,
                OffloadHiddenIgnorePatterns = project.OffloadHiddenIgnorePatterns.ToList(),
                OffloadDoubleVerifySource = project.OffloadDoubleVerifySource,
                OffloadAutoEjectSource = project.OffloadAutoEjectSource,
                OffloadFakeFormatBeforeEject = project.OffloadFakeFormatBeforeEject,
                OffloadRequireTwoTargetsForFakeFormat = project.OffloadRequireTwoTargetsForFakeFormat,
                OffloadAllowSubfolderFakeFormat = project.OffloadAllowSubfolderFakeFormat,
                OffloadAutoGenerateProxies = project.OffloadAutoGenerateProxies,
                OffloadAutoProxyCodecPreset = project.OffloadAutoProxyCodecPreset,
                OffloadAutoProxyResolution = project.OffloadAutoProxyResolution,
                OffloadAutoProxyBitrateMbps = project.OffloadAutoProxyBitrateMbps,
                OffloadAutoProxyBurnInTimecode = project.OffloadAutoProxyBurnInTimecode,
                OffloadAutoProxyBurnInClipName = project.OffloadAutoProxyBurnInClipName,
                Cameras = project.CameraMemories.Select(c => new ProjectCameraMemory
                {
                    CameraName = c.CameraName,
                    CameraModel = c.CameraModel,
                    FolderTokenTemplate = c.FolderTokenTemplate,
                    LastRollLabel = c.LastRollLabel,
                    UsesLastCompletedRollSemantics = c.UsesLastCompletedRollSemantics,
                    RollDigits = c.RollDigits,
                    KnownCardSerials = includeOwnCardSerials ? c.KnownCardSerials.ToList() : new List<string>(),
                    RenameRules = c.RenameRules.ToList(),
                    LastUsedUtc = c.LastUsedUtc
                }).ToList(),
                DiffPresets = project.DiffPresets.Select(p => new ProjectOffloadPreset
                {
                    PresetId = p.PresetId,
                    Name = p.Name,
                    LinkedDriveSerials = includeOwnCardSerials ? p.LinkedDriveSerials.ToList() : new List<string>(),
                    LinkedCameraNames = p.LinkedCameraNames.ToList(),
                    AutoStartOnRecognition = p.AutoStartOnRecognition,
                    FolderTokenTemplate = p.FolderTokenTemplate,
                    RenameRules = p.RenameRules?.ToList(),
                    ChecksumAlgorithm = p.ChecksumAlgorithm,
                    VerificationTiming = p.VerificationTiming,
                    SkipExistingVerified = p.SkipExistingVerified,
                    IgnoreHiddenFiles = p.IgnoreHiddenFiles,
                    AutoGenerateProxies = p.AutoGenerateProxies,
                    AutoEjectSource = p.AutoEjectSource,
                    FakeFormatBeforeEject = p.FakeFormatBeforeEject
                    // Note: OverrideDestinationRoots (local drive paths) is NEVER shared!
                }).ToList(),
                BackupSlots = project.BackupSlots.Select(s => new ProjectBackupSlot
                {
                    SlotId = s.SlotId,
                    SlotIndex = s.SlotIndex,
                    Label = s.Label,
                    HardwareId = s.HardwareId,
                    RelativeFolderPath = s.RelativeFolderPath,
                    HardwareIdHistory = s.HardwareIdHistory.ToList()
                }).ToList(),
                DeviceAliases = project.ShareState != null
                    ? new Dictionary<string, string>(project.ShareState.DeviceAliases, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };
        }

        /// <summary>
        /// Applies an imported or merged SharedProjectPayload onto a DitProject while enforcing:
        ///   - Higher local roll counters are NEVER lowered (Spec D4 &amp; D6)
        ///   - Existing backup slot HardwareIds are NEVER overwritten unless explicitly confirmed (Spec D7)
        ///   - Local-only fields (CustomLogoPath, OffloadDestinationRoots, cloud targets) stay intact!
        /// </summary>
        public static void ApplySharedPayloadToProject(DitProject target, SharedProjectPayload incoming, bool allowConfirmedSlotHwidUpdate = false)
        {
            target.Name = incoming.Name;
            target.ShootDayNumber = Math.Max(target.ShootDayNumber, incoming.ShootDayNumber);
            if (!string.IsNullOrWhiteSpace(incoming.LastShootDateIso)) target.LastShootDateIso = incoming.LastShootDateIso;
            foreach (var kv in incoming.ShootDayDates) target.ShootDayDates[kv.Key] = kv.Value;
            foreach (var kv in incoming.ShootDayNames) target.ShootDayNames[kv.Key] = kv.Value;
            target.ProductionCompany = incoming.ProductionCompany;
            target.Client = incoming.Client;
            target.Director = incoming.Director;
            target.Cinematographer = incoming.Cinematographer;
            target.DitOperator = incoming.DitOperator;
            target.Notes = incoming.Notes;

            target.OffloadFolderTemplate = incoming.OffloadFolderTemplate;
            target.OffloadRenameRules = incoming.OffloadRenameRules.ToList();
            target.OffloadVerificationMode = incoming.OffloadVerificationMode;
            target.OffloadVerifyTiming = incoming.OffloadVerifyTiming;
            target.OffloadSkipExistingVerified = incoming.OffloadSkipExistingVerified;
            target.OffloadIgnoreHiddenFiles = incoming.OffloadIgnoreHiddenFiles;
            target.OffloadHiddenIgnorePatterns = incoming.OffloadHiddenIgnorePatterns.ToList();
            target.OffloadDoubleVerifySource = incoming.OffloadDoubleVerifySource;
            target.OffloadAutoEjectSource = incoming.OffloadAutoEjectSource;
            target.OffloadFakeFormatBeforeEject = incoming.OffloadFakeFormatBeforeEject;
            target.OffloadRequireTwoTargetsForFakeFormat = incoming.OffloadRequireTwoTargetsForFakeFormat;
            target.OffloadAllowSubfolderFakeFormat = incoming.OffloadAllowSubfolderFakeFormat;
            target.OffloadAutoGenerateProxies = incoming.OffloadAutoGenerateProxies;
            target.OffloadAutoProxyCodecPreset = incoming.OffloadAutoProxyCodecPreset;
            target.OffloadAutoProxyResolution = incoming.OffloadAutoProxyResolution;
            target.OffloadAutoProxyBitrateMbps = incoming.OffloadAutoProxyBitrateMbps;
            target.OffloadAutoProxyBurnInTimecode = incoming.OffloadAutoProxyBurnInTimecode;
            target.OffloadAutoProxyBurnInClipName = incoming.OffloadAutoProxyBurnInClipName;

            // Merge cameras: higher local roll counters are NEVER lowered!
            foreach (var incCam in incoming.Cameras)
            {
                var localCam = target.CameraMemories.FirstOrDefault(c =>
                    string.Equals(c.CameraName, incCam.CameraName, StringComparison.OrdinalIgnoreCase));
                if (localCam == null)
                {
                    target.CameraMemories.Add(incCam);
                }
                else
                {
                    localCam.LastRollLabel = PickHigherRoll(localCam.LastRollLabel, incCam.LastRollLabel);
                    localCam.UsesLastCompletedRollSemantics = true;
                    localCam.RollDigits = Math.Max(localCam.RollDigits, incCam.RollDigits);
                    if (!string.IsNullOrWhiteSpace(incCam.CameraModel)) localCam.CameraModel = incCam.CameraModel;
                }
            }

            // Merge presets by PresetId
            foreach (var incPreset in incoming.DiffPresets)
            {
                int idx = target.DiffPresets.FindIndex(p => string.Equals(p.PresetId, incPreset.PresetId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) target.DiffPresets[idx] = incPreset;
                else target.DiffPresets.Add(incPreset);
            }

            // Protected Backup Slots (Spec D7): NEVER overwrite an existing slot's HardwareId on import/normal sync!
            foreach (var incSlot in incoming.BackupSlots)
            {
                var existing = target.BackupSlots.FirstOrDefault(s => string.Equals(s.SlotId, incSlot.SlotId, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    target.BackupSlots.Add(incSlot);
                }
                else if (allowConfirmedSlotHwidUpdate &&
                         !string.Equals(existing.HardwareId, incSlot.HardwareId, StringComparison.OrdinalIgnoreCase))
                {
                    existing.HardwareId = incSlot.HardwareId;
                    existing.Label = incSlot.Label;
                    existing.RelativeFolderPath = incSlot.RelativeFolderPath;
                    existing.HardwareIdHistory = incSlot.HardwareIdHistory.ToList();
                }
                else
                {
                    // Slot is locked: keep existing.HardwareId untouched!
                    existing.RelativeFolderPath = incSlot.RelativeFolderPath;
                    if (string.IsNullOrWhiteSpace(existing.Label)) existing.Label = incSlot.Label;
                }
            }

            if (target.ShareState != null)
            {
                foreach (var kv in incoming.DeviceAliases)
                    target.ShareState.DeviceAliases[kv.Key] = kv.Value;
            }
        }

        /// <summary>
        /// Three-way merge for delta sync (Spec D4 &amp; Board 12):
        ///   - Roll counters always take the higher value.
        ///   - Field changed on only one side applies cleanly.
        ///   - Same field changed on both sides produces a Conflict for the user to resolve.
        ///   - Slot HardwareId changes are flagged so they are NEVER auto-applied!
        /// </summary>
        public static ProjectMergeResult MergeThreeWay(
            SharedProjectPayload baseState,
            SharedProjectPayload localState,
            SharedProjectPayload remoteState)
        {
            var merged = Clone(localState);
            var applied = new List<ProjectFieldChange>();
            var conflicts = new List<ProjectSyncConflict>();
            bool hasSlotHwidChange = false;

            void MergeScalar<T>(string key, string label, Func<SharedProjectPayload, T> getter, Action<SharedProjectPayload, T> setter)
            {
                string bJson = JsonSerializer.Serialize(getter(baseState), CompactJson);
                string lJson = JsonSerializer.Serialize(getter(localState), CompactJson);
                string rJson = JsonSerializer.Serialize(getter(remoteState), CompactJson);

                bool localChanged = !string.Equals(bJson, lJson, StringComparison.Ordinal);
                bool remoteChanged = !string.Equals(bJson, rJson, StringComparison.Ordinal);

                if (!remoteChanged || string.Equals(lJson, rJson, StringComparison.Ordinal))
                    return;

                if (!localChanged)
                {
                    setter(merged, getter(remoteState));
                    applied.Add(new ProjectFieldChange
                    {
                        FieldKey = key,
                        DisplayLabel = label,
                        OldSummary = getter(localState)?.ToString() ?? string.Empty,
                        NewSummary = getter(remoteState)?.ToString() ?? string.Empty
                    });
                }
                else
                {
                    conflicts.Add(new ProjectSyncConflict
                    {
                        FieldKey = key,
                        DisplayLabel = label,
                        LocalValueSummary = getter(localState)?.ToString() ?? string.Empty,
                        RemoteValueSummary = getter(remoteState)?.ToString() ?? string.Empty
                    });
                }
            }

            MergeScalar("Name", "Project name", p => p.Name, (p, v) => p.Name = v);
            MergeScalar("OffloadFolderTemplate", "Folder structure", p => p.OffloadFolderTemplate, (p, v) => p.OffloadFolderTemplate = v);
            MergeScalar("OffloadVerificationMode", "Checksum algorithm", p => p.OffloadVerificationMode, (p, v) => p.OffloadVerificationMode = v);
            MergeScalar("OffloadVerifyTiming", "Verification mode", p => p.OffloadVerifyTiming, (p, v) => p.OffloadVerifyTiming = v);
            MergeScalar("OffloadSkipExistingVerified", "Skip existing clips", p => p.OffloadSkipExistingVerified, (p, v) => p.OffloadSkipExistingVerified = v);
            MergeScalar("OffloadIgnoreHiddenFiles", "Ignore hidden files", p => p.OffloadIgnoreHiddenFiles, (p, v) => p.OffloadIgnoreHiddenFiles = v);
            MergeScalar("OffloadAutoEjectSource", "Auto-Eject", p => p.OffloadAutoEjectSource, (p, v) => p.OffloadAutoEjectSource = v);
            MergeScalar("OffloadFakeFormatBeforeEject", "Fake-Format", p => p.OffloadFakeFormatBeforeEject, (p, v) => p.OffloadFakeFormatBeforeEject = v);
            MergeScalar("OffloadAutoGenerateProxies", "Auto-Proxy", p => p.OffloadAutoGenerateProxies, (p, v) => p.OffloadAutoGenerateProxies = v);

            // Roll counters: always merge to higher value!
            foreach (var rCam in remoteState.Cameras)
            {
                var lCam = merged.Cameras.FirstOrDefault(c => string.Equals(c.CameraName, rCam.CameraName, StringComparison.OrdinalIgnoreCase));
                if (lCam == null)
                {
                    merged.Cameras.Add(rCam);
                    applied.Add(new ProjectFieldChange
                    {
                        FieldKey = $"Camera.{rCam.CameraName}",
                        DisplayLabel = $"Cameras • {rCam.CameraName}",
                        OldSummary = "(none)",
                        NewSummary = $"last roll {rCam.LastRollLabel}"
                    });
                }
                else
                {
                    string higher = PickHigherRoll(lCam.LastRollLabel, rCam.LastRollLabel);
                    if (!string.Equals(higher, lCam.LastRollLabel, StringComparison.OrdinalIgnoreCase))
                    {
                        string oldVal = lCam.LastRollLabel;
                        lCam.LastRollLabel = higher;
                        applied.Add(new ProjectFieldChange
                        {
                            FieldKey = $"Camera.{rCam.CameraName}.LastRoll",
                            DisplayLabel = $"Cameras • {rCam.CameraName} last roll",
                            OldSummary = oldVal,
                            NewSummary = higher
                        });
                    }
                }
            }

            // Detect protected slot HardwareId changes (never auto-applied!)
            foreach (var rSlot in remoteState.BackupSlots)
            {
                var lSlot = merged.BackupSlots.FirstOrDefault(s => string.Equals(s.SlotId, rSlot.SlotId, StringComparison.OrdinalIgnoreCase));
                if (lSlot != null && !string.Equals(lSlot.HardwareId, rSlot.HardwareId, StringComparison.OrdinalIgnoreCase))
                {
                    hasSlotHwidChange = true;
                    applied.Add(new ProjectFieldChange
                    {
                        FieldKey = $"Slot.{rSlot.SlotId}.HardwareId",
                        DisplayLabel = $"SLOT {rSlot.SlotIndex} • {rSlot.Label} Hardware ID",
                        OldSummary = lSlot.HardwareId,
                        NewSummary = rSlot.HardwareId,
                        IsSlotHardwareIdChange = true
                    });
                }
            }

            return new ProjectMergeResult
            {
                MergedPayload = merged,
                AppliedChanges = applied,
                Conflicts = conflicts,
                ContainsSlotHardwareIdChange = hasSlotHwidChange
            };
        }

        /// <summary>
        /// Spec D7: Owner-only guarded mutation of a backup slot's shared Hardware ID.
        /// Blocked for non-owners and blocked whenever any offload is running or queued.
        /// Keeps full history so the owner can restore the old ID at any time.
        /// </summary>
        public static (bool Success, string Message) ChangeSlotHardwareId(
            DitProject project,
            string slotId,
            string newHardwareId,
            string newLabel,
            string actorDeviceId,
            bool isOwnerDevice,
            bool hasRunningOrQueuedOffload)
        {
            if (!isOwnerDevice)
                return (false, "Only the project owner can change a shared backup slot's hardware ID.");
            if (hasRunningOrQueuedOffload)
                return (false, "Blocked while an offload is running or queued.");
            if (string.IsNullOrWhiteSpace(newHardwareId))
                return (false, "New hardware ID cannot be empty.");

            var slot = project.BackupSlots.FirstOrDefault(s => string.Equals(s.SlotId, slotId, StringComparison.OrdinalIgnoreCase));
            if (slot == null)
                return (false, $"Backup slot '{slotId}' was not found.");

            slot.HardwareIdHistory.Add(new SlotHardwareIdHistoryEntry
            {
                PreviousHardwareId = slot.HardwareId,
                PreviousLabel = slot.Label,
                NewHardwareId = newHardwareId.Trim(),
                NewLabel = string.IsNullOrWhiteSpace(newLabel) ? slot.Label : newLabel.Trim(),
                ChangedByDeviceId = actorDeviceId,
                ChangedUtc = DateTime.UtcNow
            });

            slot.HardwareId = newHardwareId.Trim();
            if (!string.IsNullOrWhiteSpace(newLabel)) slot.Label = newLabel.Trim();
            return (true, $"Updated Slot {slot.SlotIndex} shared hardware ID to {slot.ShortHardwareId} (previous ID preserved in history).");
        }

        public static (bool Success, string Message) RestorePreviousSlotHardwareId(
            DitProject project,
            string slotId,
            string actorDeviceId,
            bool isOwnerDevice,
            bool hasRunningOrQueuedOffload)
        {
            if (!isOwnerDevice)
                return (false, "Only the project owner can restore a slot's hardware ID.");
            if (hasRunningOrQueuedOffload)
                return (false, "Blocked while an offload is running or queued.");

            var slot = project.BackupSlots.FirstOrDefault(s => string.Equals(s.SlotId, slotId, StringComparison.OrdinalIgnoreCase));
            if (slot == null || slot.HardwareIdHistory.Count == 0)
                return (false, "No previous hardware ID exists in history for this slot.");

            var last = slot.HardwareIdHistory[^1];
            slot.HardwareIdHistory.Add(new SlotHardwareIdHistoryEntry
            {
                PreviousHardwareId = slot.HardwareId,
                PreviousLabel = slot.Label,
                NewHardwareId = last.PreviousHardwareId,
                NewLabel = last.PreviousLabel,
                ChangedByDeviceId = actorDeviceId,
                ChangedUtc = DateTime.UtcNow
            });

            slot.HardwareId = last.PreviousHardwareId;
            if (!string.IsNullOrWhiteSpace(last.PreviousLabel)) slot.Label = last.PreviousLabel;
            return (true, $"Restored Slot {slot.SlotIndex} hardware ID to {slot.ShortHardwareId}.");
        }

        public static string PickHigherRoll(string rollA, string rollB)
        {
            int numA = ExtractTrailingNumber(rollA);
            int numB = ExtractTrailingNumber(rollB);
            if (numB > numA) return rollB;
            return string.IsNullOrWhiteSpace(rollA) ? rollB : rollA;
        }

        private static int ExtractTrailingNumber(string? roll)
        {
            if (string.IsNullOrWhiteSpace(roll)) return 0;
            var digits = new string(roll.Trim().Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
            return int.TryParse(digits, out int n) ? n : 0;
        }

        private static SharedProjectPayload Clone(SharedProjectPayload src)
            => JsonSerializer.Deserialize<SharedProjectPayload>(JsonSerializer.Serialize(src, CompactJson))!;
    }
}
