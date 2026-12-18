using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.MHL;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        private readonly AscMhlVerifier _mhlVerifier = new();
        private CancellationTokenSource? _mhlVerifyCts;

        [ObservableProperty] private bool _isMhlVerifierModalOpen = false;
        [ObservableProperty] private string _mhlVerifyFolderPath = string.Empty;
        [ObservableProperty] private bool _isMhlVerifying = false;
        [ObservableProperty] private double _mhlVerifyProgressPercent = 0;
        [ObservableProperty] private string _mhlVerifyStatusText = "Select any backup drive or folder containing an ascmhl\\ folder to verify every file cryptographically.";
        [ObservableProperty] private bool _hasMhlVerifyResult = false;
        [ObservableProperty] private string _mhlVerifyVerdictTitle = string.Empty;
        [ObservableProperty] private string _mhlVerifyVerdictColor = "#10B981";
        [ObservableProperty] private string _mhlVerifySummaryLine = string.Empty;

        public ObservableCollection<MhlFileVerificationItem> MhlVerifyItems { get; } = new();

        [RelayCommand]
        private void OpenMhlVerifierModal(string? initialFolderPath = null)
        {
            if (!string.IsNullOrWhiteSpace(initialFolderPath))
            {
                MhlVerifyFolderPath = initialFolderPath;
            }
            IsMhlVerifierModalOpen = true;
            if (!string.IsNullOrWhiteSpace(initialFolderPath) && Directory.Exists(initialFolderPath) && !IsMhlVerifying)
            {
                _ = RunMhlVerificationAsync();
            }
        }

        [RelayCommand]
        private void CloseMhlVerifierModal()
        {
            if (IsMhlVerifying)
            {
                _mhlVerifyCts?.Cancel();
            }
            IsMhlVerifierModalOpen = false;
        }

        [RelayCommand]
        private void CancelMhlVerification()
        {
            _mhlVerifyCts?.Cancel();
            MhlVerifyStatusText = "Cancelling verification...";
        }

        [RelayCommand]
        private async Task RunMhlVerificationAsync()
        {
            if (IsMhlVerifying) return;
            string folder = MhlVerifyFolderPath?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                MhlVerifyStatusText = "Please choose an existing folder or backup drive containing an ascmhl\\ directory.";
                return;
            }

            IsMhlVerifying = true;
            HasMhlVerifyResult = false;
            MhlVerifyProgressPercent = 0;
            MhlVerifyItems.Clear();
            MhlVerifyStatusText = "Discovering ASC-MHL v2.0 chain & manifests...";

            _mhlVerifyCts?.Dispose();
            _mhlVerifyCts = new CancellationTokenSource();
            var ct = _mhlVerifyCts.Token;

            var progress = new Progress<MhlVerificationProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    MhlVerifyProgressPercent = p.PercentComplete;
                    MhlVerifyStatusText = $"Hashing ({p.FilesProcessed}/{p.TotalFiles}) • {p.SpeedMBps:F0} MB/s • {p.CurrentFile}";
                });
            });

            try
            {
                var report = await Task.Run(() => _mhlVerifier.VerifyFolderAsync(folder, progress, ct), ct);

                MhlVerifyProgressPercent = report.WasCancelled ? MhlVerifyProgressPercent : 100;
                MhlVerifyVerdictTitle = report.VerdictTitle;
                MhlVerifyVerdictColor = report.VerdictColor;
                MhlVerifySummaryLine = report.ManifestCount > 0
                    ? $"{report.ManifestCount} MHL manifest(s) • {report.SummaryLine}"
                    : "No ascmhl\\*.mhl manifest files were found in this folder.";
                MhlVerifyStatusText = report.WasCancelled
                    ? "Verification cancelled by operator."
                    : $"Completed in {report.Duration.TotalSeconds:F1}s.";

                MhlVerifyItems.Clear();
                foreach (var item in report.Items)
                    MhlVerifyItems.Add(item);

                HasMhlVerifyResult = true;

                // Record seal verification into Reports & History ledger for PDF certification!
                if (!report.WasCancelled && report.ManifestCount > 0)
                {
                    RecordMhlVerificationInLedger(report);
                }

                ShowGlobalStatus($"ASC-MHL Verify: {report.VerdictTitle} ({report.SummaryLine})");
            }
            catch (Exception ex)
            {
                MhlVerifyStatusText = $"Verification error: {ex.Message}";
            }
            finally
            {
                IsMhlVerifying = false;
            }
        }

        private void RecordMhlVerificationInLedger(MhlVerificationReport report)
        {
            try
            {
                var ownerProj = HasRealActiveProject ? ActiveProject : null;
                var record = new TransferRecord
                {
                    ProjectId = ownerProj?.ProjectId ?? string.Empty,
                    ProjectName = ownerProj?.Name ?? "Global",
                    ShootDayNumber = ownerProj?.ShootDayNumber ?? 0,
                    ShootDayDateIso = ownerProj?.ActiveShootDayDateIso ?? DateTime.Now.ToString("yyyy-MM-dd"),
                    ProductionCompany = ownerProj?.ProductionCompany ?? string.Empty,
                    Client = ownerProj?.Client ?? string.Empty,
                    Director = ownerProj?.Director ?? string.Empty,
                    Cinematographer = ownerProj?.Cinematographer ?? string.Empty,
                    DitOperator = !string.IsNullOrWhiteSpace(ownerProj?.DitOperator) ? ownerProj.DitOperator : OperatorName,
                    CustomLogoPath = ownerProj?.CustomLogoPath ?? string.Empty,
                    JobName = $"ASC-MHL Seal Verify — {Path.GetFileName(report.RootFolderPath)}",
                    JobType = "ASC-MHL Verify",
                    StartedUtc = report.StartedUtc,
                    CompletedUtc = report.CompletedUtc,
                    DurationSeconds = Math.Max(0, report.Duration.TotalSeconds),
                    VerificationMode = report.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Algorithm))?.Algorithm ?? "ASC-MHL v2.0",
                    MhlPaths = report.ManifestFiles.Select(m => Path.Combine(report.RootFolderPath, "ascmhl", m)).ToList(),
                    FilesCopied = report.VerifiedOkCount,
                    FilesFailed = report.HashMismatchCount + report.MissingCount + report.ErrorCount,
                    TotalBytesTransferred = report.TotalBytesVerified,
                    Status = report.IsSealedClean ? "Completed" : "Failed"
                };

                _stateManager.SaveTransferRecord(record);
                ReloadTransferHistory();
            }
            catch { }
        }
    }
}
