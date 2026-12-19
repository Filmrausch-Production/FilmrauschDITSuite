using System;
using System.Collections.Generic;
using System.IO;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Engine
{
    public sealed class PostOffloadActionOutcome
    {
        public bool FakeFormatRequested { get; init; }
        public bool FakeFormatAttempted { get; set; }
        public bool FakeFormatSucceeded { get; set; }
        public bool FakeFormatBlocked { get; set; }
        public string? FakeFormatBlockReason { get; set; }

        public bool EjectRequested { get; init; }
        public bool EjectAttempted { get; set; }
        public bool EjectSucceeded { get; set; }
        public bool EjectBlocked { get; set; }
        public string? EjectBlockReason { get; set; }

        public List<string> ExecutionOrder { get; } = new();
        public List<string> Messages { get; } = new();
    }

    /// <summary>
    /// Enforces strict post-offload safety ordering (A3 / B5):
    ///   1. All targets cryptographically verified (hash != None, 0 failed files, MHL written for every target)
    ///   2. Fake-Format (Parashoot) — ONLY if all preconditions pass; never skipped silently
    ///   3. Safe Eject — NEVER runs if Fake-Format was requested and failed or was blocked!
    /// </summary>
    public static class PostOffloadActionCoordinator
    {
        public static PostOffloadActionOutcome Execute(
            OffloadRequest req,
            TransferRecord auditRecord,
            bool hashVerificationEnabled,
            bool sourceDriveIsRemovableCameraCard,
            Func<string, (bool Success, string Message)> runFakeFormat,
            Func<string, (bool Success, string Message)> runSafeEject)
        {
            var outcome = new PostOffloadActionOutcome
            {
                FakeFormatRequested = req.FakeFormatBeforeEject,
                EjectRequested = req.AutoEjectSource
            };

            if (!req.FakeFormatBeforeEject && !req.AutoEjectSource)
                return outcome;

            string? srcRoot = null;
            bool sourceIsWholeCardRoot = false;
            try
            {
                srcRoot = Path.GetPathRoot(Path.GetFullPath(req.SourcePath));
                if (!string.IsNullOrEmpty(srcRoot))
                {
                    sourceIsWholeCardRoot = string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(req.SourcePath)),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(srcRoot)),
                        StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { }

            // Collect all blocking reasons explicitly — never skip silently!
            var commonBlockReasons = new List<string>();
            if (string.IsNullOrEmpty(srcRoot))
                commonBlockReasons.Add("source volume root could not be resolved");
            if (!hashVerificationEnabled)
                commonBlockReasons.Add("checksum verification was disabled ('None')");
            if (auditRecord.FilesFailed > 0)
                commonBlockReasons.Add($"{auditRecord.FilesFailed} file(s) failed verification");
            if (auditRecord.MhlPaths.Count < req.DestinationRoots.Count)
                commonBlockReasons.Add($"only {auditRecord.MhlPaths.Count} of {req.DestinationRoots.Count} destination(s) have a verified ASC-MHL seal");
            if (!sourceIsWholeCardRoot && !req.AllowSubfolderFakeFormat)
                commonBlockReasons.Add("source is a subfolder and 'Allow Fake-Format / Auto-Eject on subfolder offloads' is disabled in Project Settings");

            // Step 1: Fake-Format (Parashoot)
            if (req.FakeFormatBeforeEject)
            {
                var ffBlockReasons = new List<string>(commonBlockReasons);
                if (req.RequireTwoTargetsForFakeFormat && req.DestinationRoots.Count < 2)
                    ffBlockReasons.Add($"Project Safety requires >= 2 verified backup targets (only {req.DestinationRoots.Count} configured)");
                if (!sourceDriveIsRemovableCameraCard)
                    ffBlockReasons.Add("source drive is not recognized as an ejectable removable camera card");

                if (ffBlockReasons.Count > 0)
                {
                    outcome.FakeFormatBlocked = true;
                    outcome.FakeFormatBlockReason = string.Join("; ", ffBlockReasons);
                    outcome.Messages.Add($"Fake-Format BLOCKED: {outcome.FakeFormatBlockReason}.");

                    if (req.AutoEjectSource)
                    {
                        outcome.EjectBlocked = true;
                        outcome.EjectBlockReason = "Auto-Eject aborted because Fake-Format was requested and did not run";
                        outcome.Messages.Add($"Auto-Eject SKIPPED: {outcome.EjectBlockReason}.");
                    }
                    return outcome;
                }

                outcome.FakeFormatAttempted = true;
                outcome.ExecutionOrder.Add("FakeFormat");
                var (ffOk, ffMsg) = runFakeFormat(srcRoot!);
                outcome.FakeFormatSucceeded = ffOk;
                outcome.Messages.Add(ffOk ? $"Fake-Format OK: {ffMsg}" : $"Fake-Format FAILED: {ffMsg}");

                if (!ffOk)
                {
                    if (req.AutoEjectSource)
                    {
                        outcome.EjectBlocked = true;
                        outcome.EjectBlockReason = "Auto-Eject aborted because Fake-Format did not finish successfully";
                        outcome.Messages.Add($"Auto-Eject SKIPPED: {outcome.EjectBlockReason}.");
                    }
                    return outcome;
                }
            }

            // Step 2: Auto-Eject (only runs if Fake-Format was not requested OR succeeded cleanly!)
            if (req.AutoEjectSource)
            {
                var ejectBlockReasons = new List<string>(commonBlockReasons);
                if (!sourceDriveIsRemovableCameraCard)
                    ejectBlockReasons.Add("source drive is not ejectable");

                if (ejectBlockReasons.Count > 0)
                {
                    outcome.EjectBlocked = true;
                    outcome.EjectBlockReason = string.Join("; ", ejectBlockReasons);
                    outcome.Messages.Add($"Auto-Eject BLOCKED: {outcome.EjectBlockReason}.");
                    return outcome;
                }

                outcome.EjectAttempted = true;
                outcome.ExecutionOrder.Add("AutoEject");
                var (ejOk, ejMsg) = runSafeEject(srcRoot!);
                outcome.EjectSucceeded = ejOk;
                outcome.Messages.Add($"Auto-Eject {srcRoot}: {ejMsg}");
            }

            return outcome;
        }
    }
}
