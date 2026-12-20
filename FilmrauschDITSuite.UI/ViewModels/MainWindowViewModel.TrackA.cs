using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Hardware;
using FilmrauschDITSuite.IO.Reporting;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- TRACK A1: PARTIAL FILE POLICY, RETROACTIVE VERIFY NOW & RESUME ---

        public string[] PartialFilePolicyOptions { get; } =
        {
            "Remove incomplete file and list in report (Recommended)",
            "Keep incomplete file flagged (.incomplete)"
        };

        [ObservableProperty] private string _settingsPartialFilePolicy = "Remove incomplete file and list in report (Recommended)";
        [ObservableProperty] private bool _isRetroactiveVerifying = false;

        private PartialFileCleanupPolicy ResolveSelectedPartialFilePolicy()
            => SettingsPartialFilePolicy.Contains("Keep", StringComparison.OrdinalIgnoreCase)
                ? PartialFileCleanupPolicy.KeepFlaggedIncomplete
                : PartialFileCleanupPolicy.RemoveAndList;

        private string FormatPartialFilePolicy(PartialFileCleanupPolicy policy)
            => policy == PartialFileCleanupPolicy.KeepFlaggedIncomplete
                ? PartialFilePolicyOptions[1]
                : PartialFilePolicyOptions[0];

        [RelayCommand]
        private async Task VerifyNowTransferRecordAsync(TransferRecord? record)
        {
            if (record == null || IsRetroactiveVerifying) return;
            if (!record.HasUnverifiedFiles)
            {
                ShowReportsBanner("All files in this transfer run are already verified.");
                return;
            }

            IsRetroactiveVerifying = true;
            ShowGlobalStatus($"Verifying {record.UnverifiedFilesCount} unverified clip(s) from '{record.JobName}'...");
            try
            {
                var svc = new RetroactiveVerifyService();
                var progress = new Progress<(int Done, int Total, string CurrentFile)>(p =>
                {
                    if (!string.IsNullOrWhiteSpace(p.CurrentFile))
                        ShowGlobalStatus($"Verifying ({p.Done + 1}/{p.Total}): {p.CurrentFile}");
                });

                var result = await svc.VerifyUnverifiedFilesAsync(record, progress);
                _stateManager.SaveTransferRecord(record);

                Dispatcher.UIThread.Post(() =>
                {
                    ReloadTransferHistory();
                    if (SelectedHistoryRecord?.RecordId == record.RecordId)
                    {
                        SelectedHistoryRecord = TransferHistory.FirstOrDefault(r => r.RecordId == record.RecordId) ?? record;
                        HasSelectedHistoryRecord = SelectedHistoryRecord != null;
                    }
                    ShowReportsBanner(result.SummaryMessage);
                    ShowGlobalStatus(result.SummaryMessage);
                });
            }
            catch (Exception ex)
            {
                ShowReportsBanner($"Retroactive verification failed: {ex.Message}");
                ShowGlobalStatus($"Verification failed: {ex.Message}");
            }
            finally
            {
                IsRetroactiveVerifying = false;
            }
        }

        [RelayCommand]
        private async Task ResumeTransferRecordAsync(TransferRecord? record)
        {
            if (record == null) return;

            if (string.Equals(record.JobType, "Multi-Folder Sync", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(record.ProfileId))
            {
                var profile = _allSyncProfiles.FirstOrDefault(p => p.SyncID == record.ProfileId);
                if (profile != null)
                {
                    NavigateTo("Sync");
                    await SyncNowAsync(profile);
                    return;
                }
            }

            if (string.Equals(record.JobType, "Offload", StringComparison.OrdinalIgnoreCase))
            {
                string? srcFile = record.Files.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f.SourcePath))?.SourcePath;
                string? srcDir = !string.IsNullOrWhiteSpace(srcFile) ? Path.GetDirectoryName(srcFile) : null;

                if (!string.IsNullOrWhiteSpace(srcDir) && Directory.Exists(srcDir))
                {
                    NavigateTo("Offload");
                    SetOffloadSourcePath(srcDir);
                    ShowGlobalStatus($"Loaded source '{srcDir}' to resume '{record.JobName}' — verified clips will be skipped automatically.");
                    await RunOffloadPreFlightAsync();
                    return;
                }

                ShowReportsBanner($"Cannot resume '{record.JobName}' — original source card/folder is not mounted.");
                return;
            }

            ShowReportsBanner($"Cannot resume '{record.JobName}' — matching sync profile or source card was not found.");
        }

        [RelayCommand]
        private async Task ResumeDoneJobAsync(SyncJob? job)
        {
            if (job == null) return;

            if (job.OffloadRequest != null)
            {
                if (!Directory.Exists(job.OffloadRequest.SourcePath))
                {
                    ShowGlobalStatus($"Cannot resume '{job.Name}' — source '{job.OffloadRequest.SourcePath}' is offline.");
                    return;
                }

                // Re-queue frozen offload with SkipExistingVerified = true so completed clips are skipped cleanly
                var req = job.OffloadRequest;
                req.JobId = Guid.NewGuid().ToString("N");
                req.SkipExistingVerified = true;
                req.PartialFilePolicy = ResolveSelectedPartialFilePolicy();

                var resumed = new SyncJob
                {
                    Name = $"{job.Name} (Resume)",
                    ProjectId = job.ProjectId,
                    ProjectName = job.ProjectName,
                    ShootDay = job.ShootDay,
                    VerificationMode = req.VerificationMode,
                    OffloadRequest = req
                };
                _pipelineManager.Enqueue(resumed);
                RefreshPipelineUI();
                RefreshV12JobsPanel();
                ShowGlobalStatus($"Resumed offload '{job.Name}' — already verified clips will be skipped.");
                return;
            }

            if (job.MultiPeerProfile != null)
            {
                var profile = _allSyncProfiles.FirstOrDefault(p => p.SyncID == job.MultiPeerProfile.SyncID) ?? job.MultiPeerProfile;
                await SyncNowAsync(profile);
                return;
            }

            ShowGlobalStatus($"Cannot resume '{job.Name}' — source or profile is no longer available.");
        }

        // --- TRACK A2: OFFLOAD "ASK EVERY TIME" AUTOFILL REFRESH ---

        public void NotifyOffloadAskEveryTimeAutofillChanged()
        {
            // Keep ActiveProject.CustomAutofillFields synced in memory so BuildOffloadTokenContext / Preview / Preflight pick up live edits immediately
            if (ActiveProject?.CustomAutofillFields != null)
            {
                foreach (var live in ActiveAskEveryTimeAutofillFields)
                {
                    var match = ActiveProject.CustomAutofillFields.FirstOrDefault(
                        f => string.Equals(f.Key, live.Key, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                        match.Value = live.Value ?? string.Empty;
                }
            }
            UpdateOffloadPreview();
            RefreshOffloadFilePreviews();
        }

        // --- TRACK A3: WINDOWS filmrausch-dit:// DEEP-LINK HANDLER ---

        public void HandleIncomingDeepLink(string? rawUri)
        {
            if (string.IsNullOrWhiteSpace(rawUri)) return;
            if (!UriSchemeRegistrar.TryExtractShareUrlFromDeepLink(rawUri, out string shareUrl))
            {
                ShowGlobalStatus("Ignored unrecognized deep link.");
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                OpenImportShareWithUrl(shareUrl);
                ShowGlobalStatus("Opened Import Shared Project from filmrausch-dit:// link.");
            });
        }
    }
}
