using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.IO.Feedback;
using FilmrauschDITSuite.UI.Services;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        private const string FeedbackEmailAddress = "info@filmrausch-production.com";

        // --- UPDATE CHANGELOG OVERLAY STATE (SHOWN BEFORE DOWNLOADING OR INSTALLING) ---
        [ObservableProperty] private bool _isUpdateChangelogOverlayOpen = false;
        [ObservableProperty] private bool _isAppUpdateAvailable = false;
        [ObservableProperty] private bool _isDownloadingUpdate = false;
        [ObservableProperty] private int _updateDownloadProgress = 0;
        [ObservableProperty] private string _pendingUpdateVersion = string.Empty;
        [ObservableProperty] private string _pendingUpdateReleaseDate = string.Empty;
        [ObservableProperty] private string _pendingUpdateChangelog = string.Empty;
        [ObservableProperty] private string _pendingUpdateReleaseUrl = $"{UpdateService.ReleasesRepoUrl}/releases";

        public bool HasPendingUpdateChangelog => !string.IsNullOrWhiteSpace(PendingUpdateChangelog);
        public bool ShowUpdateBottomBar => IsAppUpdateAvailable || IsAppUpdateReady;
        public string UpdateHeaderComparison => string.IsNullOrWhiteSpace(PendingUpdateVersion)
            ? $"Current: {AppVersionDisplay}"
            : $"{AppVersionDisplay}  ->  v{PendingUpdateVersion}" +
              (string.IsNullOrWhiteSpace(PendingUpdateReleaseDate) ? string.Empty : $"  ({PendingUpdateReleaseDate})");

        partial void OnPendingUpdateChangelogChanged(string value) => OnPropertyChanged(nameof(HasPendingUpdateChangelog));
        partial void OnPendingUpdateVersionChanged(string value) => OnPropertyChanged(nameof(UpdateHeaderComparison));
        partial void OnPendingUpdateReleaseDateChanged(string value) => OnPropertyChanged(nameof(UpdateHeaderComparison));
        partial void OnIsAppUpdateAvailableChanged(bool value) => OnPropertyChanged(nameof(ShowUpdateBottomBar));

        [RelayCommand]
        private void OpenUpdateChangelogOverlay()
        {
            IsUpdateChangelogOverlayOpen = true;
        }

        [RelayCommand]
        private void CloseUpdateChangelogOverlay()
        {
            IsUpdateChangelogOverlayOpen = false;
        }

        [RelayCommand]
        private async Task DownloadPendingUpdateAsync()
        {
            if (IsDownloadingUpdate || IsAppUpdateReady || !IsAppUpdateAvailable) return;
            IsDownloadingUpdate = true;
            UpdateDownloadProgress = 0;
            SettingsUpdateStatusText = $"Downloading update v{PendingUpdateVersion}... 0%";

            try
            {
                var res = await _updateService.DownloadPendingUpdateAsync(pct =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        UpdateDownloadProgress = pct;
                        SettingsUpdateStatusText = $"Downloading update v{PendingUpdateVersion}... {pct}%";
                    });
                });

                SettingsUpdateStatusText = res.StatusMessage;
                if (res.UpdateDownloaded && !string.IsNullOrEmpty(res.TargetVersion))
                {
                    UpdateDownloadProgress = 100;
                    IsAppUpdateReady = true;
                    AppUpdateReadyLabel = $"Update Ready (v{res.TargetVersion}) — Review Changelog & Install";
                    ShowGlobalStatus($"Update v{res.TargetVersion} downloaded — click 'Restart & Install' when transfers are idle.");
                }
            }
            finally
            {
                IsDownloadingUpdate = false;
            }
        }

        [RelayCommand]
        private void OpenUpdateReleaseOnGitHub()
        {
            string url = string.IsNullOrWhiteSpace(PendingUpdateReleaseUrl)
                ? $"{UpdateService.ReleasesRepoUrl}/releases"
                : PendingUpdateReleaseUrl;
            OpenExternalUrl(url);
        }

        // --- ANONYMOUS IN-APP FEEDBACK OVERLAY (Spec C11 / Board 11) ---
        [ObservableProperty] private bool _isFeedbackOverlayOpen = false;
        [ObservableProperty] private string _selectedFeedbackCategory = "Bug";
        public string[] FeedbackCategories { get; } = { "Bug", "Feature request", "Other" };

        [ObservableProperty] private string _feedbackTitle = string.Empty;
        [ObservableProperty] private string _feedbackDescription = string.Empty;
        [ObservableProperty] private string _feedbackContact = string.Empty;
        [ObservableProperty] private bool _feedbackIncludeDiagnostics = true;
        [ObservableProperty] private bool _isSendingFeedback = false;
        [ObservableProperty] private bool _feedbackSendFailed = false;
        [ObservableProperty] private string _feedbackValidationError = string.Empty;
        [ObservableProperty] private bool _hasFeedbackValidationError = false;
        [ObservableProperty] private string _feedbackStatusBanner = string.Empty;
        [ObservableProperty] private bool _hasFeedbackStatusBanner = false;
        [ObservableProperty] private string _feedbackExactPreview = string.Empty;

        partial void OnSelectedFeedbackCategoryChanged(string value) => RefreshFeedbackExactPreview();
        partial void OnFeedbackDescriptionChanged(string value)
        {
            RefreshFeedbackExactPreview();
            OnPropertyChanged(nameof(CanSubmitFeedback));
        }

        partial void OnIsSendingFeedbackChanged(bool value) => OnPropertyChanged(nameof(CanSubmitFeedback));

        public bool CanSubmitFeedback =>
            !IsSendingFeedback &&
            !string.IsNullOrWhiteSpace(FeedbackDescription) &&
            FeedbackDescription.Trim().Length >= 5;
        partial void OnFeedbackContactChanged(string value) => RefreshFeedbackExactPreview();
        partial void OnFeedbackIncludeDiagnosticsChanged(bool value) => RefreshFeedbackExactPreview();

        [RelayCommand]
        private void OpenFeedbackOverlay()
        {
            FeedbackValidationError = string.Empty;
            HasFeedbackValidationError = false;
            FeedbackStatusBanner = string.Empty;
            HasFeedbackStatusBanner = false;
            FeedbackSendFailed = false;
            RefreshFeedbackExactPreview();
            IsFeedbackOverlayOpen = true;
        }

        [RelayCommand]
        private void CloseFeedbackOverlay()
        {
            IsFeedbackOverlayOpen = false;
        }

        private AnonymousFeedbackPayload BuildAnonymousFeedbackPayload()
        {
            string cat = SelectedFeedbackCategory switch
            {
                "Feature request" => "feature",
                "Other" => "other",
                _ => "bug"
            };

            return new AnonymousFeedbackPayload
            {
                Category = cat,
                Message = FeedbackDescription?.Trim() ?? string.Empty,
                Contact = FeedbackContact?.Trim() ?? string.Empty,
                TechnicalInfo = FeedbackIncludeDiagnostics
                    ? new AnonymousFeedbackTechnicalInfo
                    {
                        AppVersion = AppVersionDisplay,
                        OsVersion = RuntimeInformation.OSDescription,
                        LogTail = AnonymousFeedbackClient.SanitizeLogText(
                            $"ActiveTab={GetActiveTabName()} | Decoders={ProxyFfmpegBadge}/{ProxyGpuBadge}/{ProxyBrawBadge} | Status={GlobalStatusMessage}")
                    }
                    : null
            };
        }

        private void RefreshFeedbackExactPreview()
        {
            FeedbackExactPreview = AnonymousFeedbackClient.FormatExactPreview(BuildAnonymousFeedbackPayload());
        }

        public bool TryBuildFeedbackPayload(out string subject, out string body, out string githubLabel)
        {
            var payload = BuildAnonymousFeedbackPayload();
            subject = $"[{SelectedFeedbackCategory}] Feedback";
            githubLabel = payload.Category;
            body = AnonymousFeedbackClient.FormatExactPreview(payload) + "\n\n" + payload.Message;
            return !string.IsNullOrWhiteSpace(payload.Message);
        }

        [RelayCommand]
        private async Task SubmitAnonymousFeedbackAsync()
        {
            if (IsSendingFeedback) return;
            var payload = BuildAnonymousFeedbackPayload();
            if (string.IsNullOrWhiteSpace(payload.Message) || payload.Message.Length < 5)
            {
                FeedbackValidationError = "Please enter a message (at least 5 characters).";
                HasFeedbackValidationError = true;
                return;
            }

            HasFeedbackValidationError = false;
            FeedbackValidationError = string.Empty;
            HasFeedbackStatusBanner = false;
            FeedbackSendFailed = false;
            IsSendingFeedback = true;

            try
            {
                using var client = new AnonymousFeedbackClient();
                var res = await client.SendAsync(payload);
                if (res.Success)
                {
                    FeedbackStatusBanner = res.Message;
                    HasFeedbackStatusBanner = true;
                    FeedbackDescription = string.Empty;
                    FeedbackContact = string.Empty;
                    RefreshFeedbackExactPreview();
                    ShowGlobalStatus("Anonymous feedback sent to dit.filmrausch-production.com.");
                }
                else
                {
                    // Spec C11: Keep text intact, show Retry and Copy to clipboard!
                    FeedbackSendFailed = true;
                    FeedbackValidationError = res.Message;
                    HasFeedbackValidationError = true;
                }
            }
            finally
            {
                IsSendingFeedback = false;
            }
        }

        public void NotifyFeedbackCopiedToClipboard()
        {
            FeedbackStatusBanner = "Formatted feedback report copied to clipboard (and saved locally in AppData\\Feedback).";
            HasFeedbackStatusBanner = true;
            ShowGlobalStatus("Feedback report copied to clipboard.");
        }

        private string GetActiveTabName()
        {
            if (IsOffloadViewVisible) return "Offload Media";
            if (IsProfilesViewVisible) return "Sync Profiles";
            if (IsReportsViewVisible) return "Reports & History";
            if (IsCloudViewVisible) return "Cloud Delivery";
            if (IsProxyViewVisible) return "Proxy Generator";
            return "Unknown";
        }

        private static void SaveLocalFeedbackBackup(string subject, string body)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FilmrauschDITSuite", "Feedback");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"feedback_{DateTime.Now:yyyyMMdd_HHmmss_fff}.txt");
                File.WriteAllText(file, $"{subject}{Environment.NewLine}{new string('=', 60)}{Environment.NewLine}{body}");
            }
            catch { }
        }

        private static void OpenExternalUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
                    return;

                // Strictly allow ONLY https:// web links and mailto: feedback emails — block file://, cmd, ms-*, etc.
                bool allowedScheme = string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(parsed.Scheme, Uri.UriSchemeMailto, StringComparison.OrdinalIgnoreCase);
                if (!allowedScheme)
                    return;

                Process.Start(new ProcessStartInfo
                {
                    FileName = parsed.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        // --- AUTOMATIC LONG-TERM HOUSEKEEPING & MANUAL CACHE CLEANUP ---
        [ObservableProperty] private string _housekeepingStatusText = "Automatic housekeeping runs silently on startup (500 MB / 90-day MediaCache cap).";
        [ObservableProperty] private bool _isRunningHousekeeping = false;

        private async Task RunStartupHousekeepingAsync()
        {
            await Task.Delay(8000);
            try
            {
                var svc = new FilmrauschDITSuite.IO.HousekeepingService();
                var report = svc.RunCleanup(
                    _allSyncProfiles.ToList(),
                    _allProxyWatchFolders.ToList(),
                    _stateManager,
                    aggressiveManualClean: false,
                    hasActiveOperations: HasAnyRunningOrQueuedWork);
                if (report.TotalItemsRemoved > 0 || report.TombstonesCompacted > 0)
                {
                    Dispatcher.UIThread.Post(() => HousekeepingStatusText = $"Startup cleanup: {report.Summary}");
                }
            }
            catch { }
        }

        [RelayCommand]
        private void OpenCloudDeliveryNewTarget()
        {
            NavigateTo("Cloud");
            StartNewCloudTargetCommand.Execute(null);
        }

        [RelayCommand]
        private async Task RunManualHousekeepingAsync()
        {
            if (IsRunningHousekeeping) return;
            IsRunningHousekeeping = true;
            HousekeepingStatusText = "Cleaning MediaCache, orphaned state files, and temp leftovers...";
            try
            {
                bool activeWork = HasAnyRunningOrQueuedWork;
                var syncSnap = _allSyncProfiles.ToList();
                var proxySnap = _allProxyWatchFolders.ToList();
                var report = await Task.Run(() =>
                {
                    var svc = new FilmrauschDITSuite.IO.HousekeepingService();
                    return svc.RunCleanup(syncSnap, proxySnap, _stateManager, aggressiveManualClean: true, hasActiveOperations: activeWork);
                });
                HousekeepingStatusText = report.Summary;
                ShowGlobalStatus($"Housekeeping: {report.Summary}");
            }
            finally
            {
                IsRunningHousekeeping = false;
            }
        }
    }
}
