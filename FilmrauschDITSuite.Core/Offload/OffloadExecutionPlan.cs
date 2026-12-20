using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Offload
{
    public sealed record OffloadSafetyCheck(
        string Key,
        string Label,
        bool Passed,
        bool IsWarningOnly,
        string Detail);

    public sealed record OffloadPlanRenameRow(
        string OriginalRelativePath,
        string OriginalName,
        string NewName,
        string RuleLabel,
        string SizeDisplay,
        bool WasRenamed,
        bool HasCollision,
        string CollisionReason);

    public sealed record OffloadPlanSkippedRow(
        string RelativePath,
        string DestinationName,
        string Reason,
        string SizeDisplay);

    public sealed record OffloadPlanIgnoredRow(
        string RelativePath,
        string Reason);

    public sealed record OffloadPlanFolderRow(
        string TargetPath,
        int ClipCount,
        string StatusLabel,
        bool IsOnline);

    /// <summary>
    /// Immutable, SHA-256-fingerprinted Offload Execution Plan shown in the mandatory Board 23 Preflight Modal.
    /// Executing an offload verifies that the live world fingerprint still matches PlanHash before copying a single byte.
    /// </summary>
    public sealed class OffloadExecutionPlan
    {
        public string PlanHash { get; init; } = string.Empty;
        public string ShortHash => PlanHash.Length >= 8 ? PlanHash.Substring(0, 8) : PlanHash;
        public DateTimeOffset BuiltAtUtc { get; init; } = DateTimeOffset.UtcNow;

        public string SourceDisplayName { get; init; } = string.Empty;
        public string SourcePath { get; init; } = string.Empty;
        public string CameraLabel { get; init; } = string.Empty;
        public string RollLabel { get; init; } = string.Empty;
        public string ResolvedRelativeSubfolder { get; init; } = string.Empty;

        // 5 Board 23 Summary Tiles
        public int ClipsToCopy { get; init; }
        public long TotalBytesPerDestination { get; init; }
        public string TotalSizePerDestinationDisplay { get; init; } = "0 B";
        public int OnlineDestinationCount { get; init; }
        public int TotalDestinationCount { get; init; }
        public string DestinationsOnlineDisplay => $"{OnlineDestinationCount} of {TotalDestinationCount}";
        public TimeSpan EstimatedDuration { get; init; }
        public string EstimatedDurationDisplay { get; init; } = "< 1 min";
        public int SkippedCount { get; init; }
        public int IgnoredCount { get; init; }

        // 5 Board 23 Safety Checks
        public IReadOnlyList<OffloadSafetyCheck> SafetyChecks { get; init; } = Array.Empty<OffloadSafetyCheck>();

        // 4 Tabbed Tables
        public IReadOnlyList<OffloadPlanRenameRow> Renames { get; init; } = Array.Empty<OffloadPlanRenameRow>();
        public IReadOnlyList<OffloadPlanSkippedRow> Skipped { get; init; } = Array.Empty<OffloadPlanSkippedRow>();
        public IReadOnlyList<OffloadPlanIgnoredRow> Ignored { get; init; } = Array.Empty<OffloadPlanIgnoredRow>();
        public IReadOnlyList<OffloadPlanFolderRow> Folders { get; init; } = Array.Empty<OffloadPlanFolderRow>();

        // Right column
        public IReadOnlyList<string> FolderTreePreviewLines { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> WhatHappensNextSteps { get; init; } = Array.Empty<string>();

        // Guards
        public bool HasBlockingErrors { get; init; }
        public string BlockingErrorSummary { get; init; } = string.Empty;
        public bool HasOfflineTargets => OnlineDestinationCount < TotalDestinationCount;
        public bool HasAnyOnlineTarget => OnlineDestinationCount > 0;

        public bool CanConfirm(bool userConfirmedOnlineTargetsOnly)
        {
            if (HasBlockingErrors || !HasAnyOnlineTarget) return false;
            if (HasOfflineTargets && !userConfirmedOnlineTargetsOnly) return false;
            return true;
        }
    }

    public sealed class OffloadPlanBuildInput
    {
        public string SourcePath { get; init; } = string.Empty;
        public string SourceDisplayName { get; init; } = string.Empty;
        public string CameraLabel { get; init; } = string.Empty;
        public string RollLabel { get; init; } = string.Empty;
        public string ResolvedRelativeSubfolder { get; init; } = string.Empty;
        public string VerificationMode { get; init; } = "xxHash64";
        public OffloadVerificationTiming VerificationTiming { get; init; } = OffloadVerificationTiming.AfterEachClip;
        public bool IgnoreHiddenFiles { get; init; } = true;
        public bool AutoGenerateProxies { get; init; }
        public bool AutoQueueCloud { get; init; }
        public bool FakeFormatBeforeEject { get; init; }
        public bool AutoEjectSource { get; init; }
        public bool CardRecognizedBySerial { get; init; }
        public bool SlotsMatchHardwareIds { get; init; } = true;
        public IReadOnlyList<OffloadSelectableFile> SelectedFiles { get; init; } = Array.Empty<OffloadSelectableFile>();
        public IReadOnlyList<OffloadPlanIgnoredRow> IgnoredFiles { get; init; } = Array.Empty<OffloadPlanIgnoredRow>();
        public IReadOnlyList<OffloadPlanSkippedRow> SkippedFiles { get; init; } = Array.Empty<OffloadPlanSkippedRow>();
        public IReadOnlyList<OffloadDestinationCheck> Destinations { get; init; } = Array.Empty<OffloadDestinationCheck>();
        public IReadOnlyList<RegexRenameRule> RenameRules { get; init; } = Array.Empty<RegexRenameRule>();
        public double AssumedThroughputMBps { get; init; } = 320.0;
    }

    public static class OffloadExecutionPlanBuilder
    {
        private static readonly char[] IllegalWinChars = Path.GetInvalidFileNameChars();

        public static OffloadExecutionPlan Build(OffloadPlanBuildInput input)
        {
            var selected = input.SelectedFiles.Where(f => f.IsSelected).ToList();
            long totalBytes = selected.Sum(f => Math.Max(0L, f.SizeBytes));

            // 1. Build rename preview rows & detect NTFS case-insensitive collisions / illegal characters
            var renameRows = new List<OffloadPlanRenameRow>(selected.Count);
            var seenTargetsCaseInsensitive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int collisionCount = 0;

            bool hasActiveRules = input.RenameRules.Any(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern));

            foreach (var file in selected)
            {
                string origName = Path.GetFileName(file.RelativePath);
                string newPath = string.IsNullOrWhiteSpace(file.PreviewTargetPath) ? file.RelativePath : file.PreviewTargetPath;
                string newName = Path.GetFileName(newPath);
                bool wasRenamed = !string.Equals(origName, newName, StringComparison.Ordinal);

                bool hasCollision = false;
                string collisionReason = string.Empty;

                if (string.IsNullOrWhiteSpace(newName) || newName.IndexOfAny(IllegalWinChars) >= 0)
                {
                    hasCollision = true;
                    collisionReason = "Illegal filename character";
                    collisionCount++;
                }
                else
                {
                    string normKey = newPath.Replace('/', '\\').TrimStart('\\');
                    if (seenTargetsCaseInsensitive.TryGetValue(normKey, out string? existingOrig))
                    {
                        hasCollision = true;
                        collisionReason = $"Collides with {Path.GetFileName(existingOrig)} (case-insensitive)";
                        collisionCount++;
                    }
                    else
                    {
                        seenTargetsCaseInsensitive[normKey] = file.RelativePath;
                    }
                }

                string ruleLabel = wasRenamed
                    ? (hasActiveRules ? "Rename rule" : "Context route")
                    : "Unchanged";

                renameRows.Add(new OffloadPlanRenameRow(
                    file.RelativePath,
                    origName,
                    newName,
                    ruleLabel,
                    file.SizeDisplay,
                    wasRenamed,
                    hasCollision,
                    collisionReason));
            }

            // 2. Destination checks & folder rows
            var dests = input.Destinations.ToList();
            var onlineDests = dests.Where(d => d.IsOnline).ToList();
            bool enoughSpace = onlineDests.Count > 0 && onlineDests.All(d => d.HasEnoughSpace);
            bool allWritable = onlineDests.Count > 0 && onlineDests.All(d =>
                string.IsNullOrWhiteSpace(d.WarningText) ||
                !d.WarningText.Contains("read-only", StringComparison.OrdinalIgnoreCase));

            var folderRows = dests.Select(d => new OffloadPlanFolderRow(
                d.ResolvedTargetFolder,
                selected.Count,
                d.IsOnline ? (d.HasEnoughSpace ? "Online · Ready" : "Low space") : "Offline",
                d.IsOnline)).ToList();

            // 3. Build 5 Safety Checks (Board 23)
            var safetyChecks = new List<OffloadSafetyCheck>
            {
                new("space",
                    enoughSpace ? $"Enough space on {(onlineDests.Count == 2 ? "both" : onlineDests.Count.ToString())} target(s)" : "Insufficient free space",
                    enoughSpace,
                    IsWarningOnly: false,
                    enoughSpace ? "All online destinations have sufficient free capacity." : "One or more online targets do not have enough free space."),
                new("writable",
                    allWritable ? "Targets writable" : "Target not writable",
                    allWritable,
                    IsWarningOnly: false,
                    allWritable ? "Write test succeeded on all online targets." : "One or more online targets are read-only or unreachable."),
                new("collisions",
                    collisionCount == 0 ? "No name collisions" : $"{collisionCount} name collision(s)",
                    collisionCount == 0,
                    IsWarningOnly: false,
                    collisionCount == 0 ? "All destination filenames are unique (NTFS case-insensitive)." : "Resolve colliding rename rules before starting."),
                new("serial",
                    input.CardRecognizedBySerial ? "Card recognized by serial" : "Unregistered card serial",
                    input.CardRecognizedBySerial,
                    IsWarningOnly: true,
                    input.CardRecognizedBySerial ? "Physical hardware serial matched." : "New or unrecognized physical serial."),
                new("slots",
                    input.SlotsMatchHardwareIds ? "Slots match hardware IDs" : "Local slot mapping active",
                    input.SlotsMatchHardwareIds,
                    IsWarningOnly: true,
                    input.SlotsMatchHardwareIds ? "Backup targets match locked project hardware IDs." : "One or more slots use a local override mapping.")
            };

            // 4. Folder tree preview lines (Right column of Board 23)
            var treeLines = new List<string>();
            foreach (var d in onlineDests.Take(4))
            {
                treeLines.Add($"📁 {d.ResolvedTargetFolder}");
                foreach (var sample in renameRows.Take(3))
                {
                    treeLines.Add($"   └─ {sample.NewName}");
                }
                if (renameRows.Count > 3)
                {
                    treeLines.Add($"   └─ … +{renameRows.Count - 3} more clip(s)");
                }
            }
            if (treeLines.Count == 0)
            {
                treeLines.Add("No online destination targets available.");
            }

            // 5. "What happens next" numbered steps (Board 23)
            var steps = new List<string>
            {
                $"1. Copy {selected.Count} clip(s) ({FormatBytes(totalBytes)}) simultaneously to {onlineDests.Count} target(s) with inline {input.VerificationMode}.",
                input.VerificationTiming == OffloadVerificationTiming.AtEndOfTransfer
                    ? "2. Re-read destination drives once at end of transfer and verify against persisted source hashes."
                    : "2. Verify each copied clip immediately after write.",
                "3. Write ASC-MHL v2.0 verification seals and log the transfer in Reports & History."
            };
            int stepIdx = 4;
            if (input.AutoGenerateProxies)
            {
                steps.Add(input.AutoQueueCloud
                    ? $"{stepIdx++}. Queue newly offloaded clips for Auto-Proxy generation and Cloud Delivery."
                    : $"{stepIdx++}. Queue newly offloaded clips for Auto-Proxy generation.");
            }
            if (input.FakeFormatBeforeEject && input.AutoEjectSource)
            {
                steps.Add($"{stepIdx++}. After all targets verify: Parashoot Fake-Format card, then safely eject.");
            }
            else if (input.FakeFormatBeforeEject)
            {
                steps.Add($"{stepIdx++}. After all targets verify: Parashoot Fake-Format card.");
            }
            else if (input.AutoEjectSource)
            {
                steps.Add($"{stepIdx++}. After all targets verify: safely eject source card.");
            }

            // 6. ETA estimation
            double mb = totalBytes / (1024.0 * 1024.0);
            double rateMBps = Math.Max(20.0, input.AssumedThroughputMBps);
            // Factor in verification read pass
            double estSeconds = (mb / rateMBps) * 1.45;
            var estDuration = TimeSpan.FromSeconds(Math.Max(1, Math.Round(estSeconds)));

            // 7. Blocking error evaluation
            var blockers = new List<string>();
            if (selected.Count == 0) blockers.Add("No clips selected to copy.");
            if (onlineDests.Count == 0) blockers.Add("No online backup destination targets.");
            if (onlineDests.Count > 0 && !enoughSpace) blockers.Add("Insufficient free space on one or more online targets.");
            if (onlineDests.Count > 0 && !allWritable) blockers.Add("One or more online targets are not writable.");
            if (collisionCount > 0) blockers.Add($"{collisionCount} destination filename collision(s) detected.");

            string planHash = ComputeWorldFingerprint(input);

            return new OffloadExecutionPlan
            {
                PlanHash = planHash,
                BuiltAtUtc = DateTimeOffset.UtcNow,
                SourceDisplayName = string.IsNullOrWhiteSpace(input.SourceDisplayName)
                    ? Path.GetFileName(input.SourcePath.TrimEnd('\\', '/'))
                    : input.SourceDisplayName,
                SourcePath = input.SourcePath,
                CameraLabel = input.CameraLabel,
                RollLabel = input.RollLabel,
                ResolvedRelativeSubfolder = input.ResolvedRelativeSubfolder,
                ClipsToCopy = selected.Count,
                TotalBytesPerDestination = totalBytes,
                TotalSizePerDestinationDisplay = FormatBytes(totalBytes),
                OnlineDestinationCount = onlineDests.Count,
                TotalDestinationCount = dests.Count,
                EstimatedDuration = estDuration,
                EstimatedDurationDisplay = FormatDuration(estDuration),
                SkippedCount = input.SkippedFiles.Count,
                IgnoredCount = input.IgnoredFiles.Count,
                SafetyChecks = safetyChecks,
                Renames = renameRows,
                Skipped = input.SkippedFiles,
                Ignored = input.IgnoredFiles,
                Folders = folderRows,
                FolderTreePreviewLines = treeLines,
                WhatHappensNextSteps = steps,
                HasBlockingErrors = blockers.Count > 0,
                BlockingErrorSummary = string.Join(" ", blockers)
            };
        }

        /// <summary>
        /// Deterministic SHA-256 fingerprint of the current source files, naming rules, and destination state.
        /// Used right before execution to guarantee we never run a stale preflight plan.
        /// </summary>
        public static string ComputeWorldFingerprint(OffloadPlanBuildInput input)
        {
            var sb = new StringBuilder(1024);
            sb.Append("SRC|").Append(input.SourcePath).Append('|')
              .Append(input.CameraLabel).Append('|')
              .Append(input.RollLabel).Append('|')
              .Append(input.ResolvedRelativeSubfolder).Append('|')
              .Append(input.VerificationMode).Append('|')
              .Append((int)input.VerificationTiming).Append('\n');

            foreach (var f in input.SelectedFiles.Where(x => x.IsSelected).OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append("F|").Append(f.RelativePath).Append('|')
                  .Append(f.SizeBytes).Append('|')
                  .Append(f.PreviewTargetPath).Append('\n');
            }

            foreach (var d in input.Destinations.OrderBy(x => x.ResolvedTargetFolder, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append("D|").Append(d.ResolvedTargetFolder).Append('|')
                  .Append(d.IsOnline ? '1' : '0').Append('|')
                  .Append(d.HasEnoughSpace ? '1' : '0').Append('|')
                  .Append(d.FreeBytes).Append('\n');
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:0.#} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:0.#} MB";
            double gb = mb / 1024.0;
            if (gb < 1024) return $"{gb:0.##} GB";
            return $"{gb / 1024.0:0.##} TB";
        }

        public static string FormatDuration(TimeSpan ts)
        {
            if (ts.TotalSeconds < 60) return $"~{Math.Max(1, (int)Math.Round(ts.TotalSeconds))}s";
            if (ts.TotalMinutes < 60) return $"~{(int)Math.Ceiling(ts.TotalMinutes)} min";
            return $"~{(int)ts.TotalHours}h {ts.Minutes:D2}m";
        }
    }
}
