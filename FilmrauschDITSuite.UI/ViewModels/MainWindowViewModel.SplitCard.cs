using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Offload;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- TRACK A5: SPLIT-CARD MULTI-OFFLOAD COVERAGE & SMART FAKE-FORMAT UNLOCK ---

        private readonly CardBackupCoverageService _cardCoverageService = new();

        [ObservableProperty] private string _offloadCardCoverageSummary = string.Empty;
        [ObservableProperty] private bool _hasOffloadCardCoverageSummary;
        [ObservableProperty] private bool _offloadIsFinalSplitUnlockingFakeFormat;

        private string GetCurrentOffloadCardKey(string? sourcePathOverride = null)
        {
            string src = sourcePathOverride ?? OffloadSourcePath;
            if (string.IsNullOrWhiteSpace(src)) return string.Empty;
            var vol = ActiveVolumes.FirstOrDefault(v =>
                !string.IsNullOrWhiteSpace(v.LastKnownLetter) &&
                src.StartsWith(v.LastKnownLetter, StringComparison.OrdinalIgnoreCase));
            return CardBackupCoverageService.ComputeCardKey(vol?.PhysicalDiskSerial, vol?.Serial, src);
        }

        private void ApplySplitCardCoverageToScannedFiles(string sourceRootPath, IReadOnlyList<OffloadSelectableFile> scannedFiles)
        {
            if (scannedFiles == null || scannedFiles.Count == 0)
            {
                OffloadCardCoverageSummary = string.Empty;
                HasOffloadCardCoverageSummary = false;
                OffloadIsFinalSplitUnlockingFakeFormat = false;
                return;
            }

            string cardKey = GetCurrentOffloadCardKey(sourceRootPath);
            int alreadyFullyBackedUp = 0;
            foreach (var sf in scannedFiles)
            {
                int count = _cardCoverageService.GetClipBackupCount(cardKey, sf.RelativePath, sf.SizeBytes, sf.LastWriteUtcTicks);
                sf.VerifiedBackupCount = count;
                if (count >= 2) alreadyFullyBackedUp++;
            }

            // If some clips on this card were already verified (>=2x) in an earlier split offload,
            // pre-deselect them automatically so the DIT immediately sees the remaining clips to offload!
            if (alreadyFullyBackedUp > 0 && alreadyFullyBackedUp < scannedFiles.Count)
            {
                foreach (var sf in scannedFiles)
                {
                    if (sf.IsAlreadyFullyBackedUp)
                        sf.IsSelected = false;
                }
            }
        }

        public CardSplitCoverageSummary EvaluateCurrentSplitCardCoverage()
        {
            if (string.IsNullOrWhiteSpace(OffloadSourcePath) || OffloadSelectableFiles.Count == 0)
            {
                OffloadCardCoverageSummary = string.Empty;
                HasOffloadCardCoverageSummary = false;
                OffloadIsFinalSplitUnlockingFakeFormat = false;
                return new CardSplitCoverageSummary(0, 0, 0, 0, false, false, string.Empty);
            }

            string cardKey = GetCurrentOffloadCardKey();
            var allClips = OffloadSelectableFiles
                .Select(f => new CardClipFingerprint(f.RelativePath, f.SizeBytes, f.LastWriteUtcTicks))
                .ToList();
            var selectedRels = new HashSet<string>(
                OffloadSelectableFiles.Where(f => f.IsSelected).Select(f => f.RelativePath),
                StringComparer.OrdinalIgnoreCase);

            int reqBackups = OffloadRequireTwoTargetsForFakeFormat ? 2 : 1;
            var summary = _cardCoverageService.EvaluateSplitCoverage(
                cardKey,
                allClips,
                selectedRels,
                OffloadDestinationRoots.ToList(),
                reqBackups);

            OffloadCardCoverageSummary = summary.CoverageSummaryDisplay;
            HasOffloadCardCoverageSummary = !string.IsNullOrWhiteSpace(summary.CoverageSummaryDisplay);
            OffloadIsFinalSplitUnlockingFakeFormat = summary.IsFinalSplitOffload && summary.CanUnlockFakeFormat;
            return summary;
        }

        [RelayCommand]
        private void SelectUnbackedOffloadFiles()
        {
            if (OffloadSelectableFiles.Count == 0) return;
            foreach (var sf in OffloadSelectableFiles)
            {
                sf.IsSelected = !sf.IsAlreadyFullyBackedUp;
            }
            RefreshOffloadFilePreviews();
            EvaluateCurrentSplitCardCoverage();
        }

        private void RecordCompletedOffloadCardCoverage(OffloadRequest req, TransferRecord auditRecord)
        {
            if (req == null || auditRecord == null) return;
            string cardKey = CardBackupCoverageService.ComputeCardKey(
                req.SourceHardwareSerial,
                req.SourceVolumeSerial,
                req.SourcePath);

            if (string.IsNullOrWhiteSpace(cardKey)) return;

            bool wasFakeFormatted = auditRecord.PostOffloadNotes.Any(n =>
                n.Contains("Fake-Format", StringComparison.OrdinalIgnoreCase) &&
                (n.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("succeeded", StringComparison.OrdinalIgnoreCase) ||
                 n.Contains("formatted", StringComparison.OrdinalIgnoreCase)) &&
                !n.Contains("blocked", StringComparison.OrdinalIgnoreCase) &&
                !n.Contains("failed", StringComparison.OrdinalIgnoreCase));

            if (wasFakeFormatted)
            {
                _cardCoverageService.ClearCardCoverage(cardKey);
                return;
            }

            _cardCoverageService.RecordVerifiedOffload(cardKey, req.SourcePath, auditRecord.Files, req.DestinationRoots);

            // If the same card is still loaded in the Offload tab, refresh per-clip badges immediately!
            if (!string.IsNullOrWhiteSpace(OffloadSourcePath) &&
                string.Equals(GetCurrentOffloadCardKey(), cardKey, StringComparison.OrdinalIgnoreCase))
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    foreach (var sf in OffloadSelectableFiles)
                    {
                        sf.VerifiedBackupCount = _cardCoverageService.GetClipBackupCount(cardKey, sf.RelativePath, sf.SizeBytes, sf.LastWriteUtcTicks);
                    }
                    EvaluateCurrentSplitCardCoverage();
                });
            }
        }
    }
}
