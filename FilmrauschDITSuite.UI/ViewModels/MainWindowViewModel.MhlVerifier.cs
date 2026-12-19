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
using FilmrauschDITSuite.IO.Media;
using FilmrauschDITSuite.IO.MHL;
using FilmrauschDITSuite.IO.Sync;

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

        partial void OnIsMhlVerifyingChanged(bool value)
        {
            NotifyWorkLockStateChanged();
            UpdateVolumeBusyLocks();
        }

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

            var mhlEta = new FilmrauschDITSuite.Core.Engine.EtaEstimator(0.25);
            var mhlSw = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<MhlVerificationProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    MhlVerifyProgressPercent = p.PercentComplete;
                    var eta = mhlEta.UpdateAndEstimate(p.BytesHashed, p.TotalBytes, mhlSw.Elapsed);
                    string etaText = FilmrauschDITSuite.Core.Engine.EtaEstimator.FormatEta(eta);
                    MhlVerifyStatusText = $"Hashing ({p.FilesProcessed}/{p.TotalFiles}) • {p.SpeedMBps:F0} MB/s • {etaText} • {p.CurrentFile}";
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

        [RelayCommand]
        private async Task VerifyAndSealProfileAsync(SyncProfile? profile)
        {
            if (profile == null) return;
            if (IsMhlVerifying)
            {
                ShowGlobalStatus("A verification job is already running.");
                return;
            }

            var activeVols = ActiveVolumes.ToList();
            var onlinePeers = profile.PeerFolders
                .Select(p =>
                {
                    profile.PeerVolumeSerials.TryGetValue(p, out string? serial);
                    return FilmrauschDITSuite.Hardware.VolumeManager.RemapPathRoot(p, serial, activeVols);
                })
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (onlinePeers.Count < 2)
            {
                ShowGlobalStatus($"Verify & Seal requires at least 2 online peer folders for '{profile.Name}' (currently {onlinePeers.Count} online).");
                return;
            }

            var ownerProj = !string.IsNullOrEmpty(profile.ProjectId)
                ? Projects.FirstOrDefault(p => string.Equals(p.ProjectId, profile.ProjectId, StringComparison.OrdinalIgnoreCase))
                : (HasRealActiveProject ? ActiveProject : null);

            var appSettings = _stateManager.LoadSettings();
            var ignoreList = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(appSettings.GlobalIgnores))
                ignoreList.AddRange(appSettings.GlobalIgnores.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (ownerProj != null && !string.IsNullOrWhiteSpace(ownerProj.CustomIgnores))
            {
                if (ownerProj.ExcludeMode == ExcludeRuleMode.Override) ignoreList.Clear();
                ignoreList.AddRange(ownerProj.CustomIgnores.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            if (!string.IsNullOrWhiteSpace(profile.Ignore))
            {
                if (profile.IgnoreMode == ExcludeRuleMode.Override) ignoreList.Clear();
                ignoreList.AddRange(profile.Ignore.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }

            string verifyAlgo = !string.IsNullOrWhiteSpace(profile.VerificationMode)
                ? profile.VerificationMode
                : appSettings.DefaultHashAlgo;

            MhlVerifyFolderPath = string.Join("  ⇄  ", onlinePeers);
            IsMhlVerifierModalOpen = true;
            IsMhlVerifying = true;
            HasMhlVerifyResult = false;
            MhlVerifyProgressPercent = 0;
            MhlVerifyItems.Clear();
            MhlVerifyStatusText = $"Scanning & hashing all files across {onlinePeers.Count} peer(s) for '{profile.Name}'...";

            _mhlVerifyCts?.Dispose();
            _mhlVerifyCts = new CancellationTokenSource();
            var ct = _mhlVerifyCts.Token;
            var startedUtc = DateTime.UtcNow;

            var peerEta = new FilmrauschDITSuite.Core.Engine.EtaEstimator(0.25);
            var peerSw = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<PeerVerifyProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    MhlVerifyProgressPercent = p.PercentComplete;
                    var eta = peerEta.UpdateAndEstimate(p.BytesHashed, p.TotalBytes, peerSw.Elapsed);
                    string etaText = FilmrauschDITSuite.Core.Engine.EtaEstimator.FormatEta(eta);
                    MhlVerifyStatusText = $"Hashing ({p.FilesProcessed}/{p.TotalFiles}) • {p.SpeedMBps:F0} MB/s • {etaText} • {p.CurrentFile}";
                });
            });

            try
            {
                var engine = new MultiPeerVerifyEngine();
                var result = await Task.Run(() => engine.VerifyAndSealPeersAsync(
                    profile.Name, onlinePeers, verifyAlgo, ignoreList, progress, ct), ct);
                var completedUtc = DateTime.UtcNow;

                MhlVerifyProgressPercent = 100;
                MhlVerifyVerdictTitle = result.IsPerfectMatch
                    ? $"100% PERFECT MATCH — SEALED WITH ASC-MHL v2.0 ({result.MhlPaths.Count} DRIVE(S))"
                    : $"DISCREPANCY DETECTED — {result.MismatchCount} MISMATCH • {result.MissingCount} MISSING";
                MhlVerifyVerdictColor = result.IsPerfectMatch ? "#10B981" : "#EF4444";
                MhlVerifySummaryLine = $"{result.SummaryLine} • {TransferFileRecord.FormatBytes(result.TotalBytesHashed)} hashed in {(completedUtc - startedUtc).TotalSeconds:F1}s";
                MhlVerifyStatusText = "Complete — full report with video stills logged to Reports & History (PDF / CSV ready).";

                MhlVerifyItems.Clear();
                foreach (var rec in result.FileRecords
                    .OrderBy(f => f.ActionKind == "Mismatch" ? 0 : f.ActionKind == "Missing" ? 1 : f.ActionKind == "Error" ? 2 : 3)
                    .ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase))
                {
                    MhlVerifyItems.Add(new MhlFileVerificationItem
                    {
                        RelativePath = rec.RelativePath,
                        FullPath = rec.SourcePath,
                        ExpectedSizeBytes = rec.SizeBytes,
                        ActualSizeBytes = rec.SizeBytes,
                        Algorithm = rec.HashAlgorithm,
                        ExpectedHash = rec.HashValue,
                        ActualHash = rec.HashValue,
                        Status = rec.ActionKind switch
                        {
                            "Verified" => MhlFileVerificationStatus.VerifiedOk,
                            "Mismatch" => MhlFileVerificationStatus.HashMismatch,
                            "Missing" => MhlFileVerificationStatus.Missing,
                            _ => MhlFileVerificationStatus.Error
                        },
                        Detail = rec.Status
                    });
                }
                HasMhlVerifyResult = true;

                // Persist full TransferRecord with every verified file so Reports & History exports complete PDF (with 4-frame stills!) & CSV
                var auditRecord = new TransferRecord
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
                    ProfileId = profile.SyncID,
                    JobName = $"Verify & Seal — {profile.Name}",
                    JobType = "Peer Verify & Seal",
                    StartedUtc = startedUtc,
                    CompletedUtc = completedUtc,
                    DurationSeconds = Math.Max(0, (completedUtc - startedUtc).TotalSeconds),
                    VerificationMode = verifyAlgo,
                    MhlPaths = result.MhlPaths,
                    FilesCopied = result.VerifiedCount,
                    FilesFailed = result.MismatchCount + result.MissingCount + result.ErrorCount,
                    TotalBytesTransferred = result.TotalBytesHashed,
                    Status = result.IsPerfectMatch ? "Completed" : "Failed",
                    Files = result.FileRecords
                };

                _stateManager.SaveTransferRecord(auditRecord);
                ReloadTransferHistory();

                // Background pre-warm 4-frame video contact strips & camera metadata into local NVMe MediaCache
                // so Daily PDF Report exports with full stills for every verified clip (including native .braw)!
                var clipsToWarm = result.FileRecords
                    .Where(f => f.IsVideoClip && File.Exists(f.SourcePath))
                    .Select(f => (FilePath: f.SourcePath, ContentHash: (string?)f.HashValue))
                    .ToList();
                if (clipsToWarm.Count > 0)
                {
                    var warmCache = new MediaCacheService();
                    var warmProbe = new MediaProbeService();
                    _ = warmCache.PreWarmClipsAsync(clipsToWarm, warmProbe);
                }

                ShowGlobalStatus($"Verify & Seal '{profile.Name}': {result.SummaryLine} — ready for PDF/CSV export in Reports & History!");
            }
            catch (OperationCanceledException)
            {
                MhlVerifyStatusText = "Multi-Peer Verify & Seal cancelled by operator.";
            }
            catch (Exception ex)
            {
                MhlVerifyStatusText = $"Verify & Seal error: {ex.Message}";
            }
            finally
            {
                IsMhlVerifying = false;
            }
        }
    }
}
