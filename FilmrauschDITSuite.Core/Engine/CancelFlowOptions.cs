using System;
using System.Collections.Generic;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Engine
{
    public enum CancelChoiceKind
    {
        Continue,
        StopEverythingNow,
        StopCopyingThenVerify,
        FinishCurrentFileThenStop,
        StopVerifyingKeepUnverified
    }

    public sealed record CancelOptionItem(
        CancelChoiceKind Kind,
        string Label,
        string Consequence,
        bool IsRecommended,
        bool IsDanger);

    public sealed record CancelDialogPlan(
        string Title,
        string StatusLine,
        IReadOnlyList<CancelOptionItem> Options);

    /// <summary>
    /// Section 11: Builds phase- and verification-mode-appropriate cancel choices for Offload &amp; Sync jobs.
    /// </summary>
    public static class CancelFlowOptionsBuilder
    {
        public static CancelDialogPlan Build(
            string jobName,
            string jobType,
            string phase,
            OffloadVerificationTiming verificationTiming,
            bool verificationEnabled,
            int filesDone,
            int totalFiles,
            long bytesDone,
            long totalBytes,
            int verifiedFiles)
        {
            bool isVerifying = !string.IsNullOrWhiteSpace(phase) &&
                               phase.Contains("Verif", StringComparison.OrdinalIgnoreCase);

            string phaseWord = isVerifying ? "Verifying" : "Copying";
            string bytesPart = totalBytes > 0
                ? $"{CombinedProgressCalculator.FormatBytes(bytesDone)} of {CombinedProgressCalculator.FormatBytes(totalBytes)}"
                : CombinedProgressCalculator.FormatBytes(bytesDone);
            string filesPart = totalFiles > 0 ? $"{filesDone} of {totalFiles} files" : $"{filesDone} files";
            string statusLine = $"{phaseWord} {filesPart}, {bytesPart}; {verifiedFiles} file(s) verified so far.";

            var options = new List<CancelOptionItem>();

            if (isVerifying)
            {
                options.Add(new CancelOptionItem(
                    CancelChoiceKind.StopVerifyingKeepUnverified,
                    "Stop verifying, keep copied files as unverified",
                    $"{Math.Max(0, filesDone - verifiedFiles)} file(s) will remain marked as Copied (unverified); you can verify them later from Reports.",
                    IsRecommended: false,
                    IsDanger: true));
            }
            else
            {
                // Phase: Copying (or Scanning)
                if (verificationEnabled && verificationTiming == OffloadVerificationTiming.AfterEachClip)
                {
                    options.Add(new CancelOptionItem(
                        CancelChoiceKind.FinishCurrentFileThenStop,
                        "Finish the current file, then stop",
                        "No half-written or half-verified file will be left behind. All completed files stay verified.",
                        IsRecommended: true,
                        IsDanger: false));
                }
                else if (verificationEnabled && filesDone > 0)
                {
                    options.Add(new CancelOptionItem(
                        CancelChoiceKind.StopCopyingThenVerify,
                        "Stop copying, then verify what is already copied",
                        $"Stops copying immediately and verifies the {filesDone} file(s) already written so they can be sealed in ASC-MHL.",
                        IsRecommended: true,
                        IsDanger: false));
                }

                options.Add(new CancelOptionItem(
                    CancelChoiceKind.StopEverythingNow,
                    "Stop everything now",
                    $"Stops immediately. The file currently being written will be removed as incomplete, and {Math.Max(0, filesDone - verifiedFiles)} copied file(s) stay unverified.",
                    IsRecommended: false,
                    IsDanger: true));
            }

            // Always include Continue as the safest default action
            options.Add(new CancelOptionItem(
                CancelChoiceKind.Continue,
                "Continue transfer",
                "Close this dialog and keep running without interruption.",
                IsRecommended: false,
                IsDanger: false));

            return new CancelDialogPlan($"Cancel {jobType}: {jobName}", statusLine, options);
        }
    }
}
