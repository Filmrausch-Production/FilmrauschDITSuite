using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Theming;
using FilmrauschDITSuite.Hardware;
using FilmrauschDITSuite.IO;
using FilmrauschDITSuite.IO.Cloud;
using FilmrauschDITSuite.IO.Offload;
using FilmrauschDITSuite.IO.Reporting;
using FilmrauschDITSuite.UI.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase, IDisposable
    {
        private readonly PipelineManager _pipelineManager;
        private readonly VolumeManager _volumeManager;
        private readonly StateManager _stateManager;
        private readonly WatchdogManager _watchdogManager;
        private readonly UpdateService _updateService = new();
        private readonly SafeEjector _safeEjector = new();
        private readonly CardFakeFormatter _cardFakeFormatter = new();
        private readonly MultiFolderSyncEngine _multiSyncEngine = new();
        private readonly SimultaneousOffloadEngine _offloadEngine = new();
        private readonly CloudDeliveryEngine _cloudEngine = new();
        private readonly RcloneService _rcloneService = new();
        private readonly DailyReportExporter _reportExporter = new();
        private readonly AsyncPauseGate _pauseGate = new();
        private readonly AsyncPauseGate _cloudPauseGate = new();
        private readonly System.Threading.CancellationTokenSource _lifetimeCts = new();
        private System.Threading.CancellationTokenSource? _cloudActiveCts;
        private readonly object _cloudQueueLock = new();
        private string? _editingCloudTargetId;
        private readonly System.Timers.Timer _dateRolloverTimer;

        private string? _editingProfileId;
        private string? _editingProjectId;
        private DitProject? _previousActiveProject;
        private bool _suppressShootDaySave;

        public event Action? RequestOpenSettings;
        public event Action? RequestOpenProjectEditor;
        public event Action? RequestForceExitApplication;
        public event Action? RequestHideToTray;

        // --- PROJECTS & AUTO-INCREMENTING SHOOT DAY ---
        public const string NoProjectId = "__NO_PROJECT__";
        private static bool IsNoProject(DitProject? p)
            => p == null || string.Equals(p.ProjectId, NoProjectId, StringComparison.OrdinalIgnoreCase);

        private static DitProject CreateNoProjectSentinel() => new()
        {
            ProjectId = NoProjectId,
            Name = "No Project",
            ShootDayNumber = 1,
            LastShootDateIso = DateTime.Now.ToString("yyyy-MM-dd")
        };

        private void PersistRealProjects()
            => _stateManager.SaveProjects(Projects.Where(p => !IsNoProject(p)).ToList());

        [ObservableProperty] private ObservableCollection<DitProject> _projects = new();
        [ObservableProperty] private DitProject? _activeProject;
        [ObservableProperty] private bool _hasRealActiveProject = true;
        [ObservableProperty] private decimal? _activeShootDayNumber = 1;
        [ObservableProperty] private string _operatorName = string.Empty;

        [ObservableProperty] private string _shootDayRolloverNotice = string.Empty;
        [ObservableProperty] private bool _hasShootDayRolloverNotice = false;
        private int? _rolloverPreviousDay;

        // --- AUTO-UPDATER (VELOPACK) STATE ---
        [ObservableProperty] private string _appVersionDisplay = "v1.0.0";
        [ObservableProperty] private bool _isCheckingForUpdates = false;
        [ObservableProperty] private bool _isAppUpdateReady = false;
        [ObservableProperty] private string _appUpdateReadyLabel = string.Empty;
        [ObservableProperty] private string _settingsUpdateStatusText = string.Empty;

        partial void OnIsAppUpdateReadyChanged(bool value) => OnPropertyChanged(nameof(ShowUpdateBottomBar));

        [RelayCommand]
        private async Task CheckForUpdatesManuallyAsync()
        {
            if (IsCheckingForUpdates || IsDownloadingUpdate) return;
            IsCheckingForUpdates = true;
            SettingsUpdateStatusText = "Checking GitHub Releases & fetching changelog...";

            try
            {
                var res = await _updateService.CheckForUpdatesOnlyAsync();
                SettingsUpdateStatusText = res.StatusMessage;

                if (!string.IsNullOrWhiteSpace(res.ChangelogText))
                {
                    PendingUpdateChangelog = ChangelogFormatter.FormatForDisplay(res.ChangelogText);
                    PendingUpdateReleaseDate = res.ReleaseDateDisplay;
                    PendingUpdateReleaseUrl = res.ReleaseUrl;
                }

                if (res.UpdateAvailable && !string.IsNullOrEmpty(res.TargetVersion))
                {
                    PendingUpdateVersion = res.TargetVersion;
                    IsAppUpdateAvailable = true;
                    IsAppUpdateReady = res.UpdateDownloaded;
                    AppUpdateReadyLabel = res.UpdateDownloaded
                        ? $"Update Ready (v{res.TargetVersion}) — Review Changelog & Install"
                        : $"Update Available (v{res.TargetVersion}) — Review Changelog & Download";
                    IsUpdateChangelogOverlayOpen = true;
                    ShowGlobalStatus($"Update v{res.TargetVersion} found — review the changelog before downloading.");
                }
                else if (!string.IsNullOrWhiteSpace(res.TargetVersion))
                {
                    PendingUpdateVersion = res.TargetVersion;
                }
            }
            finally
            {
                IsCheckingForUpdates = false;
            }
        }

        [RelayCommand]
        private void RestartAndInstallUpdate()
        {
            if (!_updateService.TryApplyUpdatesAndRestart(HasAnyRunningOrQueuedWork, out string msg))
            {
                ShowGlobalStatus(msg);
                SettingsUpdateStatusText = msg;
            }
        }

        private string _lastNotifiedUpdateVersion = string.Empty;

        private async Task RunQuietStartupUpdateCheckAsync()
        {
            var token = _lifetimeCts.Token;
            // Initial automatic check shortly after startup (3s), then re-check every 4 hours while running
            try { await Task.Delay(3000, token); } catch (OperationCanceledException) { return; }

            while (!token.IsCancellationRequested)
            {
                try
                {
                    var res = await _updateService.CheckForUpdatesOnlyAsync();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(res.ChangelogText))
                        {
                            PendingUpdateChangelog = ChangelogFormatter.FormatForDisplay(res.ChangelogText);
                            PendingUpdateReleaseDate = res.ReleaseDateDisplay;
                            PendingUpdateReleaseUrl = res.ReleaseUrl;
                        }

                        if (res.UpdateAvailable && !string.IsNullOrEmpty(res.TargetVersion))
                        {
                            PendingUpdateVersion = res.TargetVersion;
                            IsAppUpdateAvailable = true;
                            IsAppUpdateReady = res.UpdateDownloaded;
                            AppUpdateReadyLabel = res.UpdateDownloaded
                                ? $"Update Ready (v{res.TargetVersion}) — Review Changelog & Install"
                                : $"Update Available (v{res.TargetVersion}) — Review Changelog & Update";
                            SettingsUpdateStatusText = res.StatusMessage;

                            // Notify user once per newly detected version (in-app status bar + tray notification if minimized)
                            if (!string.Equals(_lastNotifiedUpdateVersion, res.TargetVersion, StringComparison.OrdinalIgnoreCase))
                            {
                                _lastNotifiedUpdateVersion = res.TargetVersion;
                                ShowGlobalStatus($"New version v{res.TargetVersion} is available — click the Update bar below to view the changelog and update.");
                                BackgroundNotificationRequested?.Invoke($"Filmrausch DIT Suite v{res.TargetVersion} is available! Open the app to review the changelog and update.");
                            }
                        }
                    });
                }
                catch { }

                try { await Task.Delay(TimeSpan.FromHours(4), token); } catch (OperationCanceledException) { return; }
            }
        }

        // --- MANUAL FAKE-FORMAT CONFIRMATION OVERLAY ---
        [ObservableProperty] private bool _hasFakeFormatConfirmOverlay = false;
        [ObservableProperty] private string _fakeFormatConfirmTitle = string.Empty;
        [ObservableProperty] private string _fakeFormatConfirmDetails = string.Empty;
        [ObservableProperty] private bool _isRunningManualFakeFormat = false;
        private VolumeEntity? _pendingManualFakeFormatVolume;

        [RelayCommand]
        private void RequestManualFakeFormat(VolumeEntity? volume)
        {
            if (volume == null) return;

            if (volume.IsSystemDrive || volume.IsVirtualDrive || !volume.IsEjectable)
            {
                ShowGlobalStatus($"BLOCKED: '{volume.LastKnownLetter}' ({volume.DisplayName}) is not a removable/ejectable drive and cannot be fake-formatted.");
                return;
            }

            if (volume.IsBusyInTransfer || _pipelineManager.IsDriveRootInUse(volume.LastKnownLetter))
            {
                ShowGlobalStatus($"Cannot fake-format {volume.LastKnownLetter} while an active transfer is using this drive.");
                return;
            }

            _pendingManualFakeFormatVolume = volume;
            FakeFormatConfirmTitle = $"FAKE-FORMAT DRIVE {volume.LastKnownLetter} ({volume.DisplayName})?";
            FakeFormatConfirmDetails =
                $"This will invalidate the Main & Backup boot sectors on {volume.LastKnownLetter} (SN {volume.Serial}) so cameras and Windows prompt to format the card.\n\n" +
                $"A reversible 8 KB recovery snapshot is saved to CardRecovery BEFORE any byte is modified — you can undo anytime via Right-Click -> Restore Fake-Formatted Card.";
            HasFakeFormatConfirmOverlay = true;
        }

        [RelayCommand]
        private void CancelManualFakeFormat()
        {
            _pendingManualFakeFormatVolume = null;
            HasFakeFormatConfirmOverlay = false;
        }

        [RelayCommand]
        private async Task ConfirmManualFakeFormatAsync()
        {
            var volume = _pendingManualFakeFormatVolume;
            if (volume == null || IsRunningManualFakeFormat) return;

            IsRunningManualFakeFormat = true;
            HasFakeFormatConfirmOverlay = false;
            _pendingManualFakeFormatVolume = null;

            // Release any active Watchdog file handles on this drive first
            string normRoot = volume.LastKnownLetter.TrimEnd('\\') + "\\";
            foreach (var p in _allSyncProfiles.Where(p => p.IsWatchdogActive && p.PeerFolders.Any(f => f.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))))
            {
                _watchdogManager.StopWatchdog(p.SyncID);
                p.IsWatchdogActive = false;
            }

            ShowGlobalStatus($"Running Parashoot Fake-Format on {volume.LastKnownLetter}...");
            string projName = IsNoProject(ActiveProject) ? "Manual" : (ActiveProject?.Name ?? "Manual");

            try
            {
                var res = await Task.Run(() => RunFakeFormatWithAutoElevation(
                    volume.LastKnownLetter,
                    volume.Serial,
                    projName,
                    "Manual",
                    volume));
                ShowGlobalStatus(res.Message);
                await Task.Delay(350);
                RefreshHardwareStatus();
            }
            finally
            {
                IsRunningManualFakeFormat = false;
            }
        }

        private FakeFormatResult RunFakeFormatWithAutoElevation(
            string driveLetter, string serial, string projectName, string rollLabel, VolumeEntity? volume)
        {
            var direct = _cardFakeFormatter.FakeFormatCard(driveLetter, serial, projectName, rollLabel, volume);
            if (direct.Success || !direct.RequiresAdmin) return direct;

            return InvokeElevatedCardHelper(
                "--fake-format",
                driveLetter,
                serial,
                projectName,
                rollLabel,
                _cardFakeFormatter.RecoveryDirectory);
        }

        private FakeFormatResult RunRestoreFakeFormatWithAutoElevation(string driveLetter)
        {
            var direct = _cardFakeFormatter.RestoreFakeFormattedCard(driveLetter);
            if (direct.Success || !direct.RequiresAdmin) return direct;

            return InvokeElevatedCardHelper(
                "--restore-fake-format",
                driveLetter,
                _cardFakeFormatter.RecoveryDirectory);
        }

        private static FakeFormatResult InvokeElevatedCardHelper(string modeFlag, string driveLetter, params string[] extraArgs)
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return new FakeFormatResult(false, "Could not locate application executable for UAC elevation.", RequiresAdmin: true);

            string resultFile = Path.Combine(Path.GetTempPath(), $"filmrausch_ff_{Guid.NewGuid():N}.json");
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                psi.ArgumentList.Add(modeFlag);
                psi.ArgumentList.Add(driveLetter);
                psi.ArgumentList.Add(resultFile);
                foreach (var a in extraArgs) psi.ArgumentList.Add(a ?? string.Empty);

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null)
                    return new FakeFormatResult(false, "Failed to launch elevated Fake-Format helper.", RequiresAdmin: true);

                proc.WaitForExit(20_000);
                if (File.Exists(resultFile))
                {
                    var parsed = System.Text.Json.JsonSerializer.Deserialize<FakeFormatResult>(File.ReadAllText(resultFile));
                    if (parsed != null) return parsed;
                }
                return new FakeFormatResult(false, "Elevated Fake-Format helper did not return a result.");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return new FakeFormatResult(false, "Administrator UAC prompt was cancelled — Fake-Format aborted.", RequiresAdmin: true);
            }
            catch (Exception ex)
            {
                return new FakeFormatResult(false, $"Elevated Fake-Format failed: {ex.Message}", RequiresAdmin: true);
            }
            finally
            {
                try { if (File.Exists(resultFile)) File.Delete(resultFile); } catch { }
            }
        }

        // --- MID-TRANSFER & QUEUED WORK EXIT / UPDATE PROTECTION OVERLAY ---
        [ObservableProperty] private bool _hasExitConfirmOverlay = false;
        [ObservableProperty] private string _exitConfirmDetails = string.Empty;

        public bool HasAnyRunningOrQueuedWork
            => HasActiveTransfer ||
               CurrentJob != null ||
               PipelineQueue.Count > 0 ||
               IsMhlVerifying ||
               IsRunningManualFakeFormat ||
               IsUndoingAbortedSync ||
               IsExportingReport ||
               _cloudActiveCts != null ||
               CloudUploadQueue.Any(i => i.Status is CloudUploadStatus.Uploading or CloudUploadStatus.Queued or CloudUploadStatus.Paused) ||
               _proxyEngine.IsBusy ||
               ProxyJobQueue.Any(j => j.Status is ProxyJobStatus.Transcoding or ProxyJobStatus.Queued);

        public bool CanInstallUpdateNow => !HasAnyRunningOrQueuedWork;

        partial void OnHasActiveTransferChanged(bool value) => NotifyWorkLockStateChanged();
        partial void OnCurrentJobChanged(SyncJob? value) => NotifyWorkLockStateChanged();
        partial void OnIsRunningManualFakeFormatChanged(bool value) => NotifyWorkLockStateChanged();
        partial void OnIsUndoingAbortedSyncChanged(bool value) => NotifyWorkLockStateChanged();
        partial void OnIsExportingReportChanged(bool value) => NotifyWorkLockStateChanged();

        private void NotifyWorkLockStateChanged()
        {
            OnPropertyChanged(nameof(HasAnyRunningOrQueuedWork));
            OnPropertyChanged(nameof(CanInstallUpdateNow));
        }

        public void PromptExitDuringTransfer()
        {
            var activeParts = new List<string>();
            if (CurrentJob != null)
                activeParts.Add($"Active transfer: '{CurrentJob.Name}' ({CurrentJobProgress:F0}%)");
            if (PipelineQueue.Count > 0)
                activeParts.Add($"{PipelineQueue.Count} queued transfer(s)");
            if (IsMhlVerifying)
                activeParts.Add("ASC-MHL / Multi-Peer verification running");
            if (IsRunningManualFakeFormat)
                activeParts.Add("Card Fake-Format in progress");
            if (IsUndoingAbortedSync)
                activeParts.Add("Sync Undo rollback in progress");
            if (IsExportingReport)
                activeParts.Add("PDF / CSV report export running");

            int activeCloud = CloudUploadQueue.Count(i => i.Status is CloudUploadStatus.Uploading or CloudUploadStatus.Queued or CloudUploadStatus.Paused);
            if (_cloudActiveCts != null || activeCloud > 0)
                activeParts.Add($"{Math.Max(1, activeCloud)} cloud upload(s) active/queued");

            int pendingProxies = ProxyJobQueue.Count(j => j.Status is ProxyJobStatus.Transcoding or ProxyJobStatus.Queued);
            if (_proxyEngine.IsBusy || pendingProxies > 0)
            {
                string pausedTag = IsProxyPaused ? " (paused — persisted to disk for next launch)" : string.Empty;
                activeParts.Add($"{Math.Max(1, pendingProxies)} proxy transcode job(s) in queue{pausedTag}");
            }

            string detail = activeParts.Count > 0
                ? string.Join("  •  ", activeParts)
                : "Work is currently active or queued.";

            ExitConfirmDetails = $"{detail}.\nClosing Filmrausch DIT Suite right now will stop active operations (queued proxy & cloud items are saved for next launch).";
            HasExitConfirmOverlay = true;
        }

        [RelayCommand]
        private void CancelExitPrompt()
        {
            HasExitConfirmOverlay = false;
        }

        [RelayCommand]
        private void MinimizeToTrayInsteadOfExit()
        {
            HasExitConfirmOverlay = false;
            RequestHideToTray?.Invoke();
        }

        [RelayCommand]
        private async Task ConfirmAbortAndExitAsync()
        {
            HasExitConfirmOverlay = false;
            PersistProxyQueue(synchronous: true);
            PersistCloudQueue(synchronous: true);
            try { _activeTransferCts?.Cancel(); } catch { }
            try { _mhlVerifyCts?.Cancel(); } catch { }
            try { _cloudActiveCts?.Cancel(); } catch { }
            try { _proxyEngine.CancelCurrentJob(); } catch { }
            await Task.Delay(300);
            RequestForceExitApplication?.Invoke();
        }

        // --- ABORTED SYNC UNDO PROMPT STATE ---
        [ObservableProperty] private bool _hasAbortedSyncUndoPrompt = false;
        [ObservableProperty] private string _abortedSyncPromptTitle = string.Empty;
        [ObservableProperty] private string _abortedSyncPromptDetails = string.Empty;
        [ObservableProperty] private bool _isUndoingAbortedSync = false;
        private SyncUndoJournal? _pendingAbortedSyncJournal;

        // --- PROJECT EDITOR MODAL PROPERTIES ---
        [ObservableProperty] private string _projectEditorTitle = "NEW PRODUCTION PROJECT";
        [ObservableProperty] private string _editProjectName = string.Empty;
        [ObservableProperty] private decimal? _editProjectShootDay = 1;
        [ObservableProperty] private string _editProjectShootDayDateIso = DateTime.Now.ToString("yyyy-MM-dd");
        [ObservableProperty] private string _editProjectProduction = string.Empty;
        [ObservableProperty] private string _editProjectClient = string.Empty;
        [ObservableProperty] private string _editProjectDirector = string.Empty;
        [ObservableProperty] private string _editProjectDop = string.Empty;
        [ObservableProperty] private string _editProjectOperator = string.Empty;
        [ObservableProperty] private string _editProjectLogoPath = string.Empty;
        [ObservableProperty] private string _editProjectNotes = string.Empty;
        [ObservableProperty] private int _editProjectSelectedTabIndex = 0;
        [ObservableProperty] private string _editProjectShootDayNamesText = string.Empty;
        public ObservableCollection<ShootDayScheduleRow> EditProjectShootDays { get; } = new();
        [ObservableProperty] private ObservableCollection<string> _editProjectOffloadDestinations = new();
        [ObservableProperty] private string _editProjectOffloadVerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)";
        [ObservableProperty] private bool _editProjectOffloadSkipExisting = true;
        [ObservableProperty] private bool _editProjectOffloadDoubleVerify = false;
        [ObservableProperty] private bool _editProjectOffloadAutoEject = false;
        [ObservableProperty] private bool _editProjectOffloadFakeFormat = false;
        [ObservableProperty] private bool _editProjectOffloadRequireTwoTargets = true;
        [ObservableProperty] private bool _editProjectOffloadAllowSubfolderFakeFormat = true;
        [ObservableProperty] private string _editProjectCustomIgnores = string.Empty;
        [ObservableProperty]
        private List<string> _projectExcludeModeOptions = new()
        {
            "Add to Global Excludes (Default)",
            "Override Global Excludes"
        };
        [ObservableProperty] private string _editProjectExcludeModeOption = "Add to Global Excludes (Default)";
        [ObservableProperty] private string _projectValidationError = string.Empty;
        [ObservableProperty] private bool _hasProjectValidationError = false;
        [ObservableProperty] private bool _canDeleteEditingProject = false;
        [ObservableProperty]
        private List<string> _projectWatchdogPolicyOptions = new()
        {
            "Use Global Setting (Default)",
            "Always Keep Active in Background",
            "Stop When Switching Away from Project"
        };
        [ObservableProperty] private string _editProjectWatchdogPolicyOption = "Use Global Setting (Default)";

        // --- HARDWARE BAY ---
        [ObservableProperty] private string _globalStatusMessage = string.Empty;
        [ObservableProperty] private bool _hasGlobalStatusMessage = false;
        [ObservableProperty] private string _hardwareStatus = "Scanning for drives...";
        [ObservableProperty] private string _hardwareBannerMessage = string.Empty;
        [ObservableProperty] private bool _hasHardwareBannerMessage = false;
        [ObservableProperty] private ObservableCollection<VolumeEntity> _activeVolumes = new();
        [ObservableProperty] private ObservableCollection<VolumeEntity> _projectVolumes = new();
        [ObservableProperty] private ObservableCollection<VolumeEntity> _otherVolumes = new();
        [ObservableProperty] private bool _hasProjectVolumes = false;
        [ObservableProperty] private string _otherVolumesHeader = "MOUNTED DRIVES";

        // --- 4-TAB NAVIGATION STATE ---
        [ObservableProperty] private bool _isOffloadViewVisible = false;
        [ObservableProperty] private bool _isProfilesViewVisible = true;
        [ObservableProperty] private bool _isReportsViewVisible = false;
        [ObservableProperty] private bool _isCloudViewVisible = false;

        // --- SYNC PROFILES INLINE SUB-VIEWS ---
        [ObservableProperty] private bool _isProfileListOpen = true;
        [ObservableProperty] private bool _isProfileEditorOpen = false;
        [ObservableProperty] private bool _isDryRunPreviewOpen = false;

        // --- ALL SAVED PROFILES + GROUPED/FILTERED VIEWS (OPTION A) ---
        private readonly List<SyncProfile> _allSyncProfiles = new();
        [ObservableProperty] private ObservableCollection<SyncProfile> _projectSyncProfiles = new();
        [ObservableProperty] private ObservableCollection<SyncProfile> _globalSyncProfiles = new();
        [ObservableProperty] private string _profileScopeFilter = "All"; // "All" | "Project" | "Global"
        [ObservableProperty] private bool _isFilterAll = true;
        [ObservableProperty] private bool _isFilterProject = false;
        [ObservableProperty] private bool _isFilterGlobal = false;
        [ObservableProperty] private bool _showProjectSyncSection = true;
        [ObservableProperty] private bool _showGlobalSyncSection = true;
        [ObservableProperty] private bool _hasNoProjectSyncs = true;
        [ObservableProperty] private bool _hasNoGlobalSyncs = true;
        [ObservableProperty] private string _profilesStatusMessage = string.Empty;
        [ObservableProperty] private bool _hasProfilesStatusMessage = false;

        // --- DRY-RUN PREVIEW & STARTUP CONFIRMATION QUEUE STATE ---
        [ObservableProperty] private MultiSyncPlan? _activeDryRunPlan;
        [ObservableProperty] private SyncProfile? _activeDryRunProfile;
        [ObservableProperty] private bool _isAnalyzingDryRun = false;
        [ObservableProperty] private string _dryRunSubtitle = "No files have been modified yet. Review every planned copy, update, move, and deletion below.";
        [ObservableProperty] private string _dryRunCancelButtonText = "Close Preview";
        [ObservableProperty] private string _dryRunQueueBadge = string.Empty;
        [ObservableProperty] private bool _hasDryRunQueueBadge = false;
        [ObservableProperty] private bool _hasMoreDryRunConfirmations = false;
        private readonly Queue<(SyncProfile Profile, MultiSyncPlan Plan, string ContextLabel)> _pendingDryRunConfirmations = new();
        private int _dryRunBatchTotal;
        private int _dryRunBatchCurrent;

        public event Action<string>? BackgroundNotificationRequested;

        // --- INLINE PROFILE EDITOR PROPERTIES ---
        [ObservableProperty] private string _profileBuilderTitle = "NEW MULTI-FOLDER SYNC PROFILE";
        [ObservableProperty] private string _profileBuilderSaveText = "Save Sync Profile";
        [ObservableProperty] private string _profileValidationError = string.Empty;
        [ObservableProperty] private bool _hasProfileValidationError = false;

        [ObservableProperty] private string _profileName = "New Multi-Folder Sync";
        [ObservableProperty] private ObservableCollection<string> _editorPeerPaths = new();
        [ObservableProperty]
        private List<string> _editorScopeOptions = new()
        {
            "Link to Active Project",
            "Global (Not connected to any project)"
        };
        [ObservableProperty] private string _selectedEditorScopeOption = "Link to Active Project";
        [ObservableProperty]
        private List<string> _verificationModes = new()
        {
            "xxHash3-64 (Next-Gen Ultra-Fast)",
            "xxHash3-128 (128-bit Ultra-Fast)",
            "xxHash64 (Camera Standard)",
            "SHA-256 (Cryptographic Standard)",
            "SHA1 (Fast & Secure)",
            "MD5 (Legacy)",
            "None (Fast Copy)"
        };
        [ObservableProperty] private string _selectedVerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)";
        [ObservableProperty] private bool _editorIncludeHeavyMedia = true;
        [ObservableProperty] private bool _editorIncludeProxies = true;
        [ObservableProperty] private bool _editorIncludeOtherFiles = true;
        [ObservableProperty]
        private List<string> _profileExcludeModeOptions = new()
        {
            "Add to Project / Global Excludes (Default)",
            "Override All Inherited Excludes"
        };
        [ObservableProperty] private string _selectedProfileExcludeModeOption = "Add to Project / Global Excludes (Default)";
        [ObservableProperty] private string _customIgnorePatterns = string.Empty;

        // --- SMART FOOTER (GLOBAL PIPELINE & ACTIVE TRANSFER) ---
        [ObservableProperty] private bool _hasActiveTransfer = false;
        [ObservableProperty] private bool _isPipelineVisible = false;

        [ObservableProperty] private ObservableCollection<SyncJob> _pipelineQueue = new();
        [ObservableProperty] private bool _isPipelineQueueEmpty = true;
        [ObservableProperty] private SyncJob? _currentJob;
        [ObservableProperty] private double _currentJobProgress;
        [ObservableProperty] private string _currentJobSpeed = "0 MB/s";
        [ObservableProperty] private string _currentJobEta = "ETA --";
        [ObservableProperty] private string _currentJobOriginText = string.Empty;
        [ObservableProperty] private string _currentJobData = "0 B / 0 B";

        [ObservableProperty] private string _currentActionText = "Preparing...";
        [ObservableProperty] private string _currentActiveFile = "";

        [ObservableProperty] private bool _isTransferPaused = false;
        [ObservableProperty] private string _pauseButtonText = "⏸ Pause";
        private System.Threading.CancellationTokenSource? _activeTransferCts;

        // --- GLOBAL SETTINGS MODAL PROPERTIES ---
        [ObservableProperty] private string _settingsOperatorName = string.Empty;
        [ObservableProperty] private bool _settingsKeepWatchdogsOnSwitch = true;
        [ObservableProperty] private bool _settingsRequireSyncConfirmation = false;
        [ObservableProperty] private bool _settingsEnableAudioChimes = true;
        [ObservableProperty] private bool _settingsCloseMinimizes = true;
        [ObservableProperty] private bool _settingsRunOnWindowsStartup = false;
        [ObservableProperty] private string _settingsDefaultHashAlgo = "xxHash3-64 (Next-Gen Ultra-Fast)";
        [ObservableProperty] private string _settingsHashRetries = "3";
        [ObservableProperty] private string _settingsBitrateThreshold = "12";
        [ObservableProperty] private string _settingsGlobalIgnores = string.Empty;
        [ObservableProperty] private string _settingsHeavyExts = string.Empty;

        // --- REPORTS & HISTORY TAB ---
        private readonly List<TransferRecord> _allTransferRecords = new();
        [ObservableProperty] private ObservableCollection<TransferRecord> _transferHistory = new();
        [ObservableProperty] private bool _isReportsArchiveMode = false;
        [ObservableProperty] private bool _isReportsActiveDayMode = true;
        [ObservableProperty] private string _reportsActiveDayTabLabel = "Active (0)";
        [ObservableProperty] private string _reportsArchiveTabLabel = "Archive (0)";
        [ObservableProperty] private string _reportsBulkArchiveButtonText = "Archive Selected";
        [ObservableProperty] private string _reportsCardArchiveButtonText = "Archive";
        [ObservableProperty] private string _reportsEmptyTitle = "No Transfers for Active Shoot Day Yet";
        [ObservableProperty] private string _reportsEmptySubtitle = "Transfers on previous days are automatically moved to the Archive tab so your Daily PDF only includes today's shoot day.";
        [ObservableProperty] private ObservableCollection<string> _reportDayFilterOptions = new() { "All Archived Days" };
        [ObservableProperty] private string _selectedReportDayFilter = "All Archived Days";
        [ObservableProperty]
        private List<string> _reportChangeFilterOptions = new()
        {
            "All Transfers",
            "With Changes Only",
            "No-Change Checks Only"
        };
        [ObservableProperty] private string _selectedReportChangeFilter = "All Transfers";
        [ObservableProperty] private bool _reportFilterCopied = true;
        [ObservableProperty] private bool _reportFilterUpdated = true;
        [ObservableProperty] private bool _reportFilterMoved = true;
        [ObservableProperty] private bool _reportFilterDeleted = true;
        [ObservableProperty] private bool _reportFilterVerified = true;
        [ObservableProperty] private bool _reportFilterSkippedLocked = true;
        [ObservableProperty] private bool _reportFilterErrors = true;
        [ObservableProperty] private bool _reportFilterNoChanges = true;
        private bool _suppressReportActionFilterRefresh = false;
        [ObservableProperty] private bool _reportIncludeGlobalRuns = true;
        [ObservableProperty] private bool _reportIncludeFileDetails = true;
        [ObservableProperty] private bool _reportIncludeFourFrameStrips = true;
        [ObservableProperty] private decimal? _reportStripFrameCount = 4m;
        [ObservableProperty] private bool _reportUseCompactTablePdf = false;
        [ObservableProperty] private bool _isExportingReport = false;
        [ObservableProperty] private bool _hasNoTransferHistory = true;
        [ObservableProperty] private string _reportsStatusMessage = string.Empty;
        [ObservableProperty] private bool _hasReportsStatusMessage = false;
        [ObservableProperty] private string _reportsSummaryStats = "0 transfers • 0 B";
        [ObservableProperty] private TransferRecord? _selectedHistoryRecord;
        [ObservableProperty] private bool _hasSelectedHistoryRecord = false;

        // --- OFFLOAD MEDIA TAB (1 -> N SIMULTANEOUS INGEST) ---
        [ObservableProperty] private string _offloadCustomName = string.Empty;
        [ObservableProperty] private string _offloadSourcePath = string.Empty;
        [ObservableProperty] private bool _hasOffloadSource = false;
        [ObservableProperty] private bool _isOffloadSettingsDrawerOpen = false;
        [ObservableProperty] private ObservableCollection<string> _offloadDestinationRoots = new();
        [ObservableProperty] private ObservableCollection<OffloadDestinationCheck> _offloadDestinationChecks = new();
        [ObservableProperty] private ObservableCollection<string> _offloadKnownCameraNames = new();
        [ObservableProperty] private string _offloadCameraLabel = "CamA";
        [ObservableProperty] private string _offloadCameraModel = string.Empty;
        [ObservableProperty] private string _offloadDetectedCameraText = string.Empty;
        [ObservableProperty] private bool _hasOffloadDetectedCamera = false;
        [ObservableProperty] private string _offloadReadOnlyWarning = string.Empty;
        [ObservableProperty] private bool _hasOffloadReadOnlyWarning = false;
        [ObservableProperty] private string _offloadBackupCheckMessage = string.Empty;
        [ObservableProperty] private string _offloadBackupCheckColor = "#9EC3E8";
        [ObservableProperty] private bool _hasOffloadBackupCheck = false;
        private CardBackupCheckState _lastBackupCheckState = CardBackupCheckState.NotBackedUp;
        [ObservableProperty] private bool _isBackupPromptOpen = false;
        [ObservableProperty] private string _backupPromptTitle = string.Empty;
        [ObservableProperty] private string _backupPromptMessage = string.Empty;
        [ObservableProperty] private bool _isBackupPromptPartial = false;
        [ObservableProperty] private string _offloadRollLabel = "A001";
        [ObservableProperty] private string _offloadFolderTemplate = "{Project}/Day{ShootDay}/{Cam}_{Roll}";
        [ObservableProperty] private string _offloadResolvedPreview = "Untitled_Production\\Day01\\CamA_A001";
        [ObservableProperty] private string _offloadVerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)";
        [ObservableProperty] private bool _offloadAutoEjectSource = false;
        [ObservableProperty] private bool _offloadFakeFormatBeforeEject = false;
        [ObservableProperty] private bool _offloadRequireTwoTargetsForFakeFormat = true;
        [ObservableProperty] private bool _offloadAllowSubfolderFakeFormat = true;
        [ObservableProperty] private bool _offloadDoubleVerifySource = false;
        [ObservableProperty] private bool _offloadSkipExistingVerified = true;
        [ObservableProperty] private ObservableCollection<RegexRenameRule> _offloadRenameRules = new();
        [ObservableProperty] private ObservableCollection<RenamePreviewItem> _offloadRenamePreviews = new();
        [ObservableProperty] private ObservableCollection<OffloadSelectableFile> _offloadSelectableFiles = new();
        [ObservableProperty] private ObservableCollection<OffloadSelectableFile> _filteredOffloadSelectableFiles = new();
        [ObservableProperty] private bool _isOffloadFilePickerOpen = false;
        [ObservableProperty] private string _offloadFileFilterText = string.Empty;
        [ObservableProperty] private bool _offloadFileFilterUseRegex = true;
        [ObservableProperty] private string _offloadFileFilterError = string.Empty;
        [ObservableProperty] private bool _hasOffloadFileFilterError = false;
        [ObservableProperty] private string _offloadBatchContextFolder = string.Empty;
        [ObservableProperty] private string _offloadFileSelectionButtonText = "☰ Select Files & Context Folders";
        private bool _suppressFileSelectionRefresh;
        [ObservableProperty] private string _offloadSourceSummary = "Drop a camera card or folder to scan";
        [ObservableProperty] private string _offloadPreFlightError = string.Empty;
        [ObservableProperty] private bool _hasOffloadPreFlightError = false;
        [ObservableProperty] private bool _canStartOffload = false;
        [ObservableProperty] private bool _isRunningOffloadPreFlight = false;

        // Offload Presets
        private readonly List<OffloadPreset> _allOffloadPresets = new();
        [ObservableProperty] private ObservableCollection<OffloadPreset> _offloadPresets = new();
        [ObservableProperty] private OffloadPreset? _selectedOffloadPreset;
        [ObservableProperty] private string _offloadPresetNameInput = string.Empty;

        // --- CLOUD DELIVERY TAB (BANDWIDTH-THROTTLED BACKGROUND UPLOADER) ---
        private readonly List<CloudDeliveryTarget> _allCloudTargets = new();
        [ObservableProperty] private ObservableCollection<CloudDeliveryTarget> _cloudTargets = new();
        [ObservableProperty] private ObservableCollection<CloudUploadItem> _cloudUploadQueue = new();
        [ObservableProperty] private bool _hasNoCloudTargets = true;
        [ObservableProperty] private bool _hasNoCloudQueueItems = true;
        [ObservableProperty] private bool _isCloudTargetEditorOpen = false;
        [ObservableProperty] private bool _isCloudPaused = false;
        [ObservableProperty] private string _cloudPauseButtonText = "⏸ Pause Uploads";
        [ObservableProperty] private string _cloudQueueSummary = "Idle — 0 queued";
        [ObservableProperty]
        private List<string> _cloudBandwidthOptions = new()
        {
            "Unlimited",
            "1 MB/s (Slow Set Wi-Fi)",
            "2 MB/s (LTE / Hotspot)",
            "5 MB/s (Standard Wi-Fi)",
            "10 MB/s (Fast Wi-Fi)",
            "25 MB/s (Ethernet)",
            "50 MB/s (Fiber)"
        };
        [ObservableProperty] private string _selectedCloudBandwidthOption = "Unlimited";
        private double _cloudMaxSpeedMBps = 0;

        // Inline Cloud Target Editor Properties
        [ObservableProperty] private string _cloudEditorTitle = "NEW CLOUD DELIVERY TARGET";
        [ObservableProperty] private string _editCloudTargetName = "Google Drive — Editorial Proxies";
        [ObservableProperty]
        private List<string> _cloudProviderOptions = new()
        {
            "Direct Cloud (Google Drive / Dropbox / OneDrive — Paste Link)",
            "Mounted Cloud Folder (G:\\, Dropbox, OneDrive, NAS)",
            "S3-Compatible (AWS S3 / Cloudflare R2 / Backblaze B2)"
        };
        [ObservableProperty] private string _selectedCloudProviderOption = "Direct Cloud (Google Drive / Dropbox / OneDrive — Paste Link)";
        [ObservableProperty] private bool _isEditCloudRcloneProvider = true;
        [ObservableProperty] private bool _isEditCloudMountedProvider = false;
        [ObservableProperty] private bool _isEditCloudS3Provider = false;
        [ObservableProperty] private bool _isRcloneInstalled = false;
        [ObservableProperty] private bool _isInstallingRclone = false;
        [ObservableProperty] private bool _isConnectingRclone = false;
        [ObservableProperty] private ObservableCollection<string> _connectedRcloneRemotes = new();
        [ObservableProperty] private string _editCloudRcloneRemote = string.Empty;
        [ObservableProperty] private string _editCloudNewRemoteName = "filmrausch_gdrive";
        [ObservableProperty] private string _editCloudOAuthClientId = string.Empty;
        [ObservableProperty] private string _editCloudOAuthClientSecret = string.Empty;
        [ObservableProperty] private List<string> _rcloneCloudKindOptions = new() { "Google Drive", "Dropbox", "OneDrive" };
        [ObservableProperty] private string _selectedRcloneCloudKindOption = "Google Drive";
        [ObservableProperty] private string _editCloudRcloneFolderLink = string.Empty;
        [ObservableProperty] private string _editCloudRcloneSubPath = string.Empty;
        [ObservableProperty] private string _editCloudParsedLinkHint = string.Empty;
        [ObservableProperty] private string _selectedCloudScopeOption = "Link to Active Project";
        [ObservableProperty] private string _editCloudDestPath = string.Empty;
        [ObservableProperty] private string _editCloudS3Endpoint = string.Empty;
        [ObservableProperty] private string _editCloudS3Bucket = string.Empty;
        [ObservableProperty] private string _editCloudS3Region = "auto";
        [ObservableProperty] private string _editCloudS3AccessKey = string.Empty;
        [ObservableProperty] private string _editCloudS3SecretKey = string.Empty;
        [ObservableProperty] private string _editCloudS3Prefix = string.Empty;
        [ObservableProperty] private bool _editCloudIncludeProxies = true;
        [ObservableProperty] private bool _editCloudIncludeLuts = true;
        [ObservableProperty] private bool _editCloudIncludeReports = true;
        [ObservableProperty] private string _cloudValidationError = string.Empty;
        [ObservableProperty] private bool _hasCloudValidationError = false;

        public MainWindowViewModel()
        {
            _pipelineManager = new PipelineManager();
            _volumeManager = new VolumeManager();
            _stateManager = new StateManager();
            _watchdogManager = new WatchdogManager();
            AppVersionDisplay = _updateService.CurrentVersionDisplay;
            SettingsUpdateStatusText = $"Current version: {AppVersionDisplay}";

            LoadGlobalSettingsAndProjects();
            LoadAppearanceSettingsIntoEditor(_stateManager.LoadSettings().Theme);
            AppThemeService.Instance.ThemeChanged += _ => Dispatcher.UIThread.Post(RefreshHeaderThemeSwitchState);

            _pipelineManager.QueueChanged += () => Dispatcher.UIThread.Post(() =>
            {
                RefreshPipelineUI();
                UpdateVolumeBusyLocks();
            });

            _volumeManager.DrivesChanged += async () =>
            {
                await Task.Delay(1000);
                Dispatcher.UIThread.Post(OnHardwareVolumesChanged);
            };

            _watchdogManager.OnAutoSyncTriggeredWithReason += (profileId, reason) =>
            {
                Dispatcher.UIThread.Post(async () =>
                {
                    var profile = _allSyncProfiles.FirstOrDefault(p => p.SyncID == profileId);
                    if (profile == null) return;

                    if (reason == WatchdogTriggerReason.OfflineFolderCameOnline)
                    {
                        ShowProfilesBanner($"Offline folder came online for '{profile.Name}' — running Dry-Run check...");
                        var plan = await Task.Run(() => _multiSyncEngine.BuildSyncPlan(profile));
                        profile.RefreshComputedStatuses();

                        if (plan.CanExecute)
                        {
                            QueueDryRunConfirmation(profile, plan, "OFFLINE FOLDER CONNECTED");
                        }
                        else if (string.IsNullOrEmpty(plan.ErrorMessage))
                        {
                            ShowProfilesBanner($"Offline folder connected for '{profile.Name}' — all online folders are already in sync.");
                        }
                        else
                        {
                            ShowProfilesBanner($"Dry-Run check for '{profile.Name}': {plan.ErrorMessage}");
                        }
                    }
                    else
                    {
                        if (_stateManager.LoadSettings().RequireSyncConfirmation)
                        {
                            ShowProfilesBanner($"Watchdog detected changes in '{profile.Name}' — building confirmation preview...");
                            var plan = await Task.Run(() => _multiSyncEngine.BuildSyncPlan(profile));
                            profile.RefreshComputedStatuses();

                            if (plan.CanExecute)
                            {
                                QueueDryRunConfirmation(profile, plan, "WATCHDOG SYNC CONFIRMATION");
                                BackgroundNotificationRequested?.Invoke($"Watchdog found changes in '{profile.Name}' — open Filmrausch to confirm sync.");
                            }
                            else if (string.IsNullOrEmpty(plan.ErrorMessage))
                            {
                                ShowProfilesBanner($"Watchdog check for '{profile.Name}' — all online folders are already in sync.");
                            }
                            else
                            {
                                ShowProfilesBanner($"Watchdog check for '{profile.Name}': {plan.ErrorMessage}");
                            }
                        }
                        else
                        {
                            // Run a fast read-only diff first so late OS flush echoes right after a sync
                            // never enqueue empty "no-change" sync runs or spam the Reports logbook.
                            var plan = await Task.Run(() => _multiSyncEngine.BuildSyncPlan(profile));
                            profile.RefreshComputedStatuses();
                            if (plan.CanExecute)
                            {
                                if (plan.DeleteCount > 0)
                                {
                                    // Decision A4: Execute all safe non-deletion operations immediately so zero time is wasted,
                                    // then pause before deletions and notify user via Board 24 Sync Preflight!
                                    var safePlan = plan.CreateSafeOnlyPlan();
                                    var deletionsPlan = plan.CreateDeletionsOnlyPlan();
                                    if (safePlan.CanExecute)
                                    {
                                        ShowProfilesBanner($"Watchdog running {safePlan.DisplayActions.Count} safe change(s) for '{profile.Name}' — paused before {plan.DeleteCount} deletion(s) for your review.");
                                        EnqueueMultiFolderSync(profile, safePlan);
                                    }
                                    else
                                    {
                                        ShowProfilesBanner($"Watchdog paused '{profile.Name}' — {plan.DeleteCount} deletion(s) require your review.");
                                    }
                                    OpenBoard24SyncPreflight(profile, deletionsPlan, "WATCHDOG PAUSED BEFORE DELETIONS");
                                    BackgroundNotificationRequested?.Invoke($"Watchdog paused before {plan.DeleteCount} deletion(s) in '{profile.Name}' — open Filmrausch to review.");
                                }
                                else
                                {
                                    ShowProfilesBanner($"Watchdog settled — running Smart Mirror sync for '{profile.Name}'...");
                                    EnqueueMultiFolderSync(profile, plan);
                                }
                            }
                        }
                    }
                });
            };

            // Check once per minute for midnight calendar-date rollover so Shooting Day auto-increments live
            _dateRolloverTimer = new System.Timers.Timer(60_000) { AutoReset = true };
            _dateRolloverTimer.Elapsed += (_, _) => Dispatcher.UIThread.Post(CheckActiveProjectDateRollover);
            _dateRolloverTimer.Start();

            RefreshHardwareStatus();
            LoadSavedProfiles();
            LoadSavedOffloadPresets();
            LoadCloudDeliveryState();
            InitializeProxyGenerator();
            RemapSavedProfilesToActiveVolumes();
            RebuildFilteredProfileLists();
            ReloadTransferHistory();
            UpdateOffloadPreview();
            Task.Run(ProcessPipelineAsync);
            Task.Run(ProcessCloudQueueAsync);
            _ = Task.Run(RunStartupSyncCheckAsync);
            _ = Task.Run(RunQuietStartupUpdateCheckAsync);
            _ = Task.Run(RunStartupHousekeepingAsync);
        }

        private async Task RunStartupSyncCheckAsync()
        {
            // Brief yield so the main window finishes rendering before scanning drives
            await Task.Delay(750);

            List<SyncProfile> profilesToCheck;
            profilesToCheck = _allSyncProfiles.ToList();
            if (profilesToCheck.Count == 0) return;

            Dispatcher.UIThread.Post(() =>
                ShowGlobalStatus($"Startup sync check: scanning {profilesToCheck.Count} Sync Profile(s)..."));

            var pending = new List<(SyncProfile Profile, MultiSyncPlan Plan)>();
            int checkedOnline = 0;

            foreach (var profile in profilesToCheck)
            {
                try
                {
                    profile.EnsurePeersMigrated();
                    int onlineCount = profile.PeerFolders.Count(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p));
                    if (onlineCount < 2) continue;

                    checkedOnline++;
                    var plan = _multiSyncEngine.BuildSyncPlan(profile);
                    if (plan.CanExecute)
                    {
                        pending.Add((profile, plan));
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[StartupCheck] Error scanning '{profile.Name}': {ex.Message}");
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                foreach (var p in profilesToCheck) p.RefreshComputedStatuses();

                if (pending.Count == 0)
                {
                    if (checkedOnline > 0)
                    {
                        ShowGlobalStatus($"Startup sync check complete — all {checkedOnline} online Sync Profile(s) are up to date.");
                    }
                    return;
                }

                foreach (var item in pending)
                {
                    QueueDryRunConfirmation(item.Profile, item.Plan, "STARTUP SYNC CHECK");
                }

                string msg = $"Startup sync check: {pending.Count} Sync Profile(s) have pending changes — review and confirm each sync.";
                ShowGlobalStatus(msg);
                BackgroundNotificationRequested?.Invoke(msg);
            });
        }

        private void QueueDryRunConfirmation(SyncProfile profile, MultiSyncPlan plan, string contextLabel)
        {
            if (IsDryRunPreviewOpen && ActiveDryRunProfile != null)
            {
                // Avoid queuing duplicate confirmation for the exact same profile
                if (string.Equals(ActiveDryRunProfile.SyncID, profile.SyncID, StringComparison.OrdinalIgnoreCase) ||
                    _pendingDryRunConfirmations.Any(x => string.Equals(x.Profile.SyncID, profile.SyncID, StringComparison.OrdinalIgnoreCase)))
                {
                    return;
                }

                _pendingDryRunConfirmations.Enqueue((profile, plan, contextLabel));
                _dryRunBatchTotal = Math.Max(_dryRunBatchTotal, 1) + 1;
                UpdateDryRunQueueChrome(contextLabel);
                return;
            }

            _dryRunBatchTotal = 1;
            _dryRunBatchCurrent = 1;
            ShowQueuedDryRunItem(profile, plan, contextLabel);
        }

        private void ShowQueuedDryRunItem(SyncProfile profile, MultiSyncPlan plan, string contextLabel)
        {
            ActiveDryRunProfile = profile;
            ActiveDryRunPlan = plan;
            UpdateDryRunQueueChrome(contextLabel);
            NavigateTo("Profiles");
            ShowProfilesSubView("DryRun");
            ShowProfilesBanner($"{contextLabel}: review changes for '{profile.Name}' and choose whether to run or skip.");
        }

        private void UpdateDryRunQueueChrome(string contextLabel)
        {
            bool isBatch = !string.IsNullOrEmpty(contextLabel);
            HasDryRunQueueBadge = isBatch;
            DryRunQueueBadge = isBatch
                ? (_dryRunBatchTotal > 1 ? $"{contextLabel}  •  {_dryRunBatchCurrent} OF {_dryRunBatchTotal}" : contextLabel)
                : string.Empty;
            DryRunSubtitle = isBatch
                ? "Should this sync run? Review the planned copies, updates, moves, and deletions below, then choose Run or Skip."
                : "No files have been modified yet. Review every planned copy, update, move, and deletion below.";
            DryRunCancelButtonText = isBatch ? "Skip This Sync" : "Close Preview";
            HasMoreDryRunConfirmations = _pendingDryRunConfirmations.Count > 0;
        }

        private void AdvanceDryRunQueueOrClose()
        {
            if (_pendingDryRunConfirmations.Count > 0)
            {
                var next = _pendingDryRunConfirmations.Dequeue();
                _dryRunBatchCurrent++;
                ShowQueuedDryRunItem(next.Profile, next.Plan, next.ContextLabel);
                return;
            }

            _dryRunBatchTotal = 0;
            _dryRunBatchCurrent = 0;
            ActiveDryRunPlan = null;
            ActiveDryRunProfile = null;
            HasDryRunQueueBadge = false;
            DryRunQueueBadge = string.Empty;
            HasMoreDryRunConfirmations = false;
            DryRunCancelButtonText = "Close Preview";
            DryRunSubtitle = "No files have been modified yet. Review every planned copy, update, move, and deletion below.";
            ShowProfilesSubView("List");
        }

        // --- PROJECT LOADING, SWITCHING & AUTO-INCREMENTING SHOOT DAY ---

        private void LoadGlobalSettingsAndProjects()
        {
            var settings = _stateManager.LoadSettings();
            OperatorName = settings.OperatorName ?? string.Empty;
            EditCloudOAuthClientId = settings.GoogleOAuthClientId ?? string.Empty;
            EditCloudOAuthClientSecret = settings.GoogleOAuthClientSecret ?? string.Empty;
            SelectedVerificationMode = MatchVerificationOption(settings.DefaultHashAlgo);

            var loadedProjects = _stateManager.LoadProjects();
            if (loadedProjects.Count == 0)
            {
                int migratedDay = 1;
                if (!string.IsNullOrWhiteSpace(settings.ActiveShootDay))
                {
                    var digits = new string(settings.ActiveShootDay.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digits, out int parsed) && parsed >= 1) migratedDay = parsed;
                }

                var defaultProject = new DitProject
                {
                    Name = string.IsNullOrWhiteSpace(settings.ActiveProjectName) ? "Untitled Production" : settings.ActiveProjectName,
                    ShootDayNumber = migratedDay,
                    LastShootDateIso = DateTime.Now.ToString("yyyy-MM-dd"),
                    DitOperator = settings.OperatorName ?? string.Empty
                };
                loadedProjects.Add(defaultProject);
                _stateManager.SaveProjects(loadedProjects);
            }

            Projects.Clear();
            Projects.Add(CreateNoProjectSentinel());
            foreach (var p in loadedProjects)
            {
                if (!IsNoProject(p)) Projects.Add(p);
            }

            DitProject initial;
            if (string.Equals(settings.ActiveProjectId, NoProjectId, StringComparison.OrdinalIgnoreCase))
            {
                initial = Projects[0];
            }
            else
            {
                initial = Projects.FirstOrDefault(p => !IsNoProject(p) && string.Equals(p.ProjectId, settings.ActiveProjectId, StringComparison.OrdinalIgnoreCase))
                          ?? Projects.FirstOrDefault(p => !IsNoProject(p))
                          ?? Projects[0];
            }

            ActiveProject = initial;
        }

        partial void OnActiveProjectChanged(DitProject? value)
        {
            if (value == null) return;

            var oldProject = _previousActiveProject;
            if (oldProject != null && !IsNoProject(oldProject) && !string.Equals(oldProject.ProjectId, value.ProjectId, StringComparison.OrdinalIgnoreCase))
            {
                // If the previous project had an unconfirmed date rollover (no offload/sync ran on it), revert cleanly!
                if (oldProject.HasPendingShootDayRollover)
                {
                    oldProject.RevertPendingShootDayRollover();
                }
                ApplyProjectSwitchWatchdogPolicy(oldProject);
            }

            DismissShootDayRollover();
            _previousActiveProject = value;
            bool isReal = !IsNoProject(value);
            HasRealActiveProject = isReal;

            // Block Offload tab whenever "No Project" is selected!
            if (!isReal && IsOffloadViewVisible)
            {
                NavigateTo("Profiles");
            }

            // Keep header Share Sync state strictly scoped to the newly selected project!
            UpdateShareSyncHeaderBadge(isReal && value.ShareState != null && !string.IsNullOrWhiteSpace(value.ShareState.ShareId)
                ? ShareSyncState.Live
                : ShareSyncState.NotShared);

            var settings = _stateManager.LoadSettings();
            if (isReal)
            {
                value.LastOpenedUtc = DateTime.UtcNow;
                settings.ActiveProjectId = value.ProjectId;
                settings.ActiveProjectName = value.Name;
                settings.ActiveShootDay = value.ShootDayDisplay;
            }
            else
            {
                settings.ActiveProjectId = NoProjectId;
                settings.ActiveProjectName = "No Project";
                settings.ActiveShootDay = string.Empty;
            }
            _ = Task.Run(() => _stateManager.SaveSettings(settings));

            _suppressShootDaySave = true;
            try
            {
                ActiveShootDayNumber = isReal ? value.ShootDayNumber : 1;
            }
            finally
            {
                _suppressShootDaySave = false;
            }

            if (isReal)
            {
                CheckActiveProjectDateRollover();
            }
            LoadProjectOffloadConfiguration(value);
            SyncCustomAutofillFieldsFromProject(isReal ? value : null);
            RefreshPlatformLinkStateFromProject(isReal ? value : null);
            RebuildFilteredProfileLists();
            RebuildOffloadPresetsList();
            RebuildCloudTargetsList();
            RefreshVisibleProxyWatchFolders();
            ReloadTransferHistory();
            UpdateOffloadPreview();
        }

        partial void OnActiveShootDayNumberChanged(decimal? value)
        {
            if (_suppressShootDaySave || IsNoProject(ActiveProject) || value == null) return;

            int newDay = Math.Max(1, (int)Math.Round(value.Value));
            if (ActiveProject!.ShootDayNumber != newDay)
            {
                if (!ActiveProject.ShootDayDates.ContainsKey(newDay))
                {
                    ActiveProject.SetDateForShootDay(newDay, DateTime.Now.ToString("yyyy-MM-dd"));
                }
                ActiveProject.ShootDayNumber = newDay;
                ActiveProject.ConfirmPendingShootDayRollover();
                PersistRealProjects();

                var settings = _stateManager.LoadSettings();
                settings.ActiveShootDay = ActiveProject.ShootDayWithDateDisplay;
                _ = Task.Run(() => _stateManager.SaveSettings(settings));
                ReloadTransferHistory();
                UpdateOffloadPreview();
            }
        }

        private void CheckActiveProjectDateRollover()
        {
            if (IsNoProject(ActiveProject)) return;

            var today = DateOnly.FromDateTime(DateTime.Now);
            if (ActiveProject!.CheckAndAutoIncrementShootDay(today, out int prevDay, out string prevDate))
            {
                _rolloverPreviousDay = prevDay;

                _suppressShootDaySave = true;
                try
                {
                    ActiveShootDayNumber = ActiveProject.ShootDayNumber;
                }
                finally
                {
                    _suppressShootDaySave = false;
                }

                // Deferred persistence: Do NOT save Projects.json yet — wait until first offload/sync confirms this shoot day!
                ShootDayRolloverNotice = $"New calendar day ({today:dd.MM.yyyy}) — '{ActiveProject.Name}' advanced from Day {prevDay:D2} to {ActiveProject.ShootDayWithDateDisplay} (will be saved on first offload/sync).";
                HasShootDayRolloverNotice = true;
                ReloadTransferHistory();
            }
        }

        private void ConfirmActiveProjectShootDayIfPending()
        {
            if (!IsNoProject(ActiveProject) && ActiveProject!.HasPendingShootDayRollover)
            {
                ActiveProject.ConfirmPendingShootDayRollover();
                PersistRealProjects();

                var settings = _stateManager.LoadSettings();
                settings.ActiveShootDay = ActiveProject.ShootDayWithDateDisplay;
                _ = Task.Run(() => _stateManager.SaveSettings(settings));
                DismissShootDayRollover();
            }
        }

        [RelayCommand]
        private void IncrementShootDay()
        {
            if (IsNoProject(ActiveProject)) return;
            ActiveShootDayNumber = Math.Min(999, (ActiveShootDayNumber ?? 1) + 1);
        }

        [RelayCommand]
        private void DecrementShootDay()
        {
            if (IsNoProject(ActiveProject)) return;
            ActiveShootDayNumber = Math.Max(1, (ActiveShootDayNumber ?? 1) - 1);
        }

        [RelayCommand]
        private void DismissProfilesBanner()
        {
            HasProfilesStatusMessage = false;
            ProfilesStatusMessage = string.Empty;
        }

        [RelayCommand]
        private void DismissHardwareBanner()
        {
            HasHardwareBannerMessage = false;
            HardwareBannerMessage = string.Empty;
        }

        [RelayCommand]
        private void UndoShootDayRollover()
        {
            if (ActiveProject != null)
            {
                if (!ActiveProject.RevertPendingShootDayRollover() && _rolloverPreviousDay.HasValue)
                {
                    ActiveProject.ShootDayNumber = _rolloverPreviousDay.Value;
                    ActiveProject.LastShootDateIso = DateTime.Now.ToString("yyyy-MM-dd");
                }
                _suppressShootDaySave = true;
                try { ActiveShootDayNumber = ActiveProject.ShootDayNumber; }
                finally { _suppressShootDaySave = false; }

                PersistRealProjects();
                ReloadTransferHistory();
                UpdateOffloadPreview();
            }
            DismissShootDayRollover();
        }

        [RelayCommand]
        private void DismissShootDayRollover()
        {
            HasShootDayRolloverNotice = false;
            ShootDayRolloverNotice = string.Empty;
            _rolloverPreviousDay = null;
        }

        private void ApplyProjectSwitchWatchdogPolicy(DitProject leavingProject)
        {
            var settings = _stateManager.LoadSettings();
            bool shouldKeepActive = leavingProject.WatchdogPolicy switch
            {
                ProjectWatchdogSwitchPolicy.KeepActive => true,
                ProjectWatchdogSwitchPolicy.StopOnSwitch => false,
                _ => settings.KeepProjectWatchdogsActiveOnSwitch
            };

            if (shouldKeepActive) return;

            int stopped = 0;
            foreach (var p in _allSyncProfiles.Where(p => string.Equals(p.ProjectId, leavingProject.ProjectId, StringComparison.OrdinalIgnoreCase) && p.IsWatchdogActive))
            {
                _watchdogManager.StopWatchdog(p.SyncID);
                p.IsWatchdogActive = false;
                stopped++;
            }

            if (stopped > 0)
            {
                ShowProfilesBanner($"Stopped {stopped} Watchdog(s) from '{leavingProject.Name}' upon switching project.");
            }
        }

        // --- PROJECT EDITOR COMMANDS ---

        [RelayCommand]
        private void StartNewProject()
        {
            _editingProjectId = null;
            ProjectEditorTitle = "NEW PRODUCTION PROJECT";
            CanDeleteEditingProject = false;
            ClearProjectValidation();

            EditProjectName = string.Empty;
            EditProjectShootDay = 1;
            EditProjectShootDayDateIso = DateTime.Now.ToString("yyyy-MM-dd");
            EditProjectProduction = string.Empty;
            EditProjectClient = string.Empty;
            EditProjectDirector = string.Empty;
            EditProjectDop = string.Empty;
            EditProjectOperator = OperatorName;
            EditProjectLogoPath = string.Empty;
            EditProjectNotes = string.Empty;
            EditProjectSelectedTabIndex = 0;
            EditProjectShootDayNamesText = string.Empty;
            EditProjectShootDays.Clear();
            EditProjectShootDays.Add(new ShootDayScheduleRow
            {
                DayNumber = 1,
                Title = string.Empty,
                DateIso = DateTime.Now.ToString("yyyy-MM-dd")
            });
            EditProjectOffloadDestinations.Clear();
            OffloadFolderTemplate = "{Project}/Day{ShootDay}/{Cam}_{Roll}";
            OffloadRenameRules.Clear();
            OffloadAutoGenerateProxies = false;
            SelectedOffloadProxyTargetModeOption = OffloadProxyTargetModeOptions[0];
            OffloadAutoProxyCustomLocationRoot = string.Empty;
            OffloadAutoProxyAdditionalLocations.Clear();
            OffloadAutoProxyIncludeSubfolder = true;
            SelectedOffloadProxyCodecOption = CodecToOption(ProxyCodecPreset.H264Editorial);
            SelectedOffloadProxyResolutionOption = ResolutionToOption(ProxyResolutionMode.HD1080p);
            OffloadAutoProxyBitrateMbps = 8;
            OffloadAutoProxyLutPath = string.Empty;
            OffloadAutoProxyUseGpu = true;
            OffloadAutoProxyBurnInTimecode = false;
            OffloadAutoProxyBurnInClipName = false;
            OffloadAutoProxyQueueToCloud = false;
            SyncOffloadAutoProxyCloudTargetChoices(Array.Empty<string>());
            EditProjectOffloadVerificationMode = VerificationModes[0];
            EditProjectOffloadSkipExisting = true;
            EditProjectOffloadDoubleVerify = false;
            EditProjectOffloadAutoEject = false;
            EditProjectOffloadFakeFormat = false;
            EditProjectOffloadRequireTwoTargets = true;
            EditProjectOffloadAllowSubfolderFakeFormat = true;
            EditProjectCustomIgnores = string.Empty;
            EditProjectExcludeModeOption = ProjectExcludeModeOptions[0];
            EditProjectWatchdogPolicyOption = ProjectWatchdogPolicyOptions[0];
            SyncProjectEditorV12State(null);
            SyncCustomAutofillFieldsFromProject(null);

            RequestOpenProjectEditor?.Invoke();
        }

        [RelayCommand]
        private void AddProjectShootDayRow()
        {
            int nextDay = EditProjectShootDays.Count > 0
                ? EditProjectShootDays.Max(r => r.DayNumber) + 1
                : 1;

            string nextDate = string.Empty;
            var lastWithDate = EditProjectShootDays
                .OrderByDescending(r => r.DayNumber)
                .FirstOrDefault(r => DateOnly.TryParseExact(r.DateIso, "yyyy-MM-dd", out _));
            if (lastWithDate != null && DateOnly.TryParseExact(lastWithDate.DateIso, "yyyy-MM-dd", out var parsedLast))
            {
                nextDate = parsedLast.AddDays(1).ToString("yyyy-MM-dd");
            }
            else if (nextDay == 1)
            {
                nextDate = DateTime.Now.ToString("yyyy-MM-dd");
            }

            EditProjectShootDays.Add(new ShootDayScheduleRow
            {
                DayNumber = nextDay,
                Title = string.Empty,
                DateIso = nextDate
            });
        }

        [RelayCommand]
        private async Task RemoveProjectShootDayRowAsync(ShootDayScheduleRow? row)
        {
            if (row == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Remove Shoot Day {row.DayNumber:D2}?",
                $"Remove Shoot Day {row.DayNumber:D2} ({row.Title}) from this project's schedule?",
                "Remove");
            if (ok) EditProjectShootDays.Remove(row);
        }

        [RelayCommand]
        private void EditActiveProjectOnTab(string? tabIndexStr)
        {
            int idx = int.TryParse(tabIndexStr, out int parsed) ? Math.Clamp(parsed, 0, 3) : 0;
            OpenEditActiveProject(idx);
        }

        [RelayCommand]
        private void EditActiveProject() => OpenEditActiveProject(0);

        private void OpenEditActiveProject(int tabIndex)
        {
            if (IsNoProject(ActiveProject))
            {
                ShowGlobalStatus("No Project is selected — choose a project or click '+' to create one.");
                return;
            }

            _editingProjectId = ActiveProject!.ProjectId;
            ProjectEditorTitle = $"PROJECT SETTINGS — {ActiveProject.Name}";
            CanDeleteEditingProject = Projects.Count(p => !IsNoProject(p)) > 1;
            EditProjectSelectedTabIndex = Math.Clamp(tabIndex, 0, 3);
            ClearProjectValidation();

            EditProjectName = ActiveProject.Name;
            EditProjectShootDay = ActiveProject.ShootDayNumber;
            EditProjectShootDayDateIso = ActiveProject.ActiveShootDayDateIso;
            EditProjectProduction = ActiveProject.ProductionCompany;
            EditProjectClient = ActiveProject.Client;
            EditProjectDirector = ActiveProject.Director;
            EditProjectDop = ActiveProject.Cinematographer;
            EditProjectOperator = ActiveProject.DitOperator;
            EditProjectLogoPath = ActiveProject.CustomLogoPath;
            EditProjectNotes = ActiveProject.Notes;
            EditProjectShootDayNamesText = ActiveProject.FormatShootDayNamesText();
            EditProjectShootDays.Clear();
            foreach (var row in ActiveProject.BuildShootDayScheduleRows())
                EditProjectShootDays.Add(row);
            if (EditProjectShootDays.Count == 0)
            {
                EditProjectShootDays.Add(new ShootDayScheduleRow
                {
                    DayNumber = ActiveProject.ShootDayNumber,
                    Title = ActiveProject.ActiveShootDayName,
                    DateIso = ActiveProject.ActiveShootDayDateIso
                });
            }
            EditProjectOffloadDestinations.Clear();
            foreach (var d in ActiveProject.OffloadDestinationRoots) EditProjectOffloadDestinations.Add(d);
            SyncOffloadProxyTargetChoices();
            SyncOffloadAutoProxyCloudTargetChoices(ActiveProject.OffloadAutoProxyCloudTargetIds);
            EditProjectOffloadVerificationMode = MatchVerificationOption(ActiveProject.OffloadVerificationMode);
            EditProjectOffloadSkipExisting = ActiveProject.OffloadSkipExistingVerified;
            EditProjectOffloadDoubleVerify = ActiveProject.OffloadDoubleVerifySource;
            EditProjectOffloadAutoEject = ActiveProject.OffloadAutoEjectSource;
            EditProjectOffloadFakeFormat = ActiveProject.OffloadFakeFormatBeforeEject;
            EditProjectOffloadRequireTwoTargets = ActiveProject.OffloadRequireTwoTargetsForFakeFormat;
            EditProjectOffloadAllowSubfolderFakeFormat = ActiveProject.OffloadAllowSubfolderFakeFormat;
            EditProjectCustomIgnores = ActiveProject.CustomIgnores;
            EditProjectExcludeModeOption = ActiveProject.ExcludeMode == ExcludeRuleMode.Override
                ? ProjectExcludeModeOptions[1]
                : ProjectExcludeModeOptions[0];
            EditProjectWatchdogPolicyOption = ActiveProject.WatchdogPolicy switch
            {
                ProjectWatchdogSwitchPolicy.KeepActive => ProjectWatchdogPolicyOptions[1],
                ProjectWatchdogSwitchPolicy.StopOnSwitch => ProjectWatchdogPolicyOptions[2],
                _ => ProjectWatchdogPolicyOptions[0]
            };
            SyncProjectEditorV12State(ActiveProject);
            SyncCustomAutofillFieldsFromProject(ActiveProject);

            RequestOpenProjectEditor?.Invoke();
        }

        public bool TrySaveProjectEditor()
        {
            ClearProjectValidation();
            string name = EditProjectName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                ProjectValidationError = "Please enter a project name.";
                HasProjectValidationError = true;
                return false;
            }

            int dayNum = Math.Max(1, (int)Math.Round(EditProjectShootDay ?? 1));
            var policy = EditProjectWatchdogPolicyOption == ProjectWatchdogPolicyOptions[1]
                ? ProjectWatchdogSwitchPolicy.KeepActive
                : EditProjectWatchdogPolicyOption == ProjectWatchdogPolicyOptions[2]
                    ? ProjectWatchdogSwitchPolicy.StopOnSwitch
                    : ProjectWatchdogSwitchPolicy.InheritGlobal;

            var excludeMode = EditProjectExcludeModeOption == ProjectExcludeModeOptions[1]
                ? ExcludeRuleMode.Override
                : ExcludeRuleMode.InheritAndAdd;

            var offloadSerials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in EditProjectOffloadDestinations)
            {
                string s = _volumeManager.GetSerialForPath(d);
                if (!string.IsNullOrWhiteSpace(s)) offloadSerials[d] = s;
            }

            if (!string.IsNullOrEmpty(_editingProjectId))
            {
                var existing = Projects.FirstOrDefault(p => p.ProjectId == _editingProjectId);
                if (existing != null)
                {
                    existing.Name = name;
                    existing.ShootDayNumber = dayNum;
                    existing.SetDateForShootDay(dayNum, string.IsNullOrWhiteSpace(EditProjectShootDayDateIso) ? DateTime.Now.ToString("yyyy-MM-dd") : EditProjectShootDayDateIso);
                    existing.ApplyShootDayScheduleRows(EditProjectShootDays);
                    existing.ConfirmPendingShootDayRollover();
                    existing.ProductionCompany = EditProjectProduction?.Trim() ?? string.Empty;
                    existing.Client = EditProjectClient?.Trim() ?? string.Empty;
                    existing.Director = EditProjectDirector?.Trim() ?? string.Empty;
                    existing.Cinematographer = EditProjectDop?.Trim() ?? string.Empty;
                    existing.DitOperator = EditProjectOperator?.Trim() ?? string.Empty;
                    existing.CustomLogoPath = EditProjectLogoPath?.Trim() ?? string.Empty;
                    existing.Notes = EditProjectNotes?.Trim() ?? string.Empty;
                    existing.OffloadDestinationRoots = EditProjectOffloadDestinations.ToList();
                    existing.OffloadDestinationVolumeSerials = offloadSerials;
                    existing.OffloadFolderTemplate = OffloadFolderTemplate?.Trim() ?? string.Empty;
                    existing.OffloadRenameRules = OffloadRenameRules.ToList();
                    existing.CustomAutofillFields = EditCustomAutofillFields.ToList();
                    existing.OffloadVerificationMode = EditProjectOffloadVerificationMode;
                    existing.OffloadVerifyTiming = OffloadVerificationTiming;
                    existing.OffloadSkipExistingVerified = OffloadSkipExistingVerified;
                    existing.OffloadIgnoreHiddenFiles = OffloadIgnoreHiddenFiles;
                    existing.OffloadDoubleVerifySource = EditProjectOffloadDoubleVerify;
                    existing.OffloadAutoEjectSource = EditProjectOffloadAutoEject;
                    existing.OffloadFakeFormatBeforeEject = EditProjectOffloadFakeFormat;
                    existing.OffloadRequireTwoTargetsForFakeFormat = EditProjectOffloadRequireTwoTargets;
                    existing.OffloadAllowSubfolderFakeFormat = EditProjectOffloadAllowSubfolderFakeFormat;
                    SaveOffloadAutoProxyToProject(existing);
                    existing.ExcludeMode = excludeMode;
                    existing.CustomIgnores = EditProjectCustomIgnores?.Trim() ?? string.Empty;
                    existing.WatchdogPolicy = policy;

                    PersistRealProjects();

                    _suppressShootDaySave = true;
                    try { ActiveShootDayNumber = existing.ShootDayNumber; }
                    finally { _suppressShootDaySave = false; }

                    LoadProjectOffloadConfiguration(existing);
                    ReloadTransferHistory();
                    UpdateOffloadPreview();
                    ShowProfilesBanner($"Saved project '{existing.Name}' ({existing.ShootDayWithDateDisplay}).");
                    return true;
                }
            }

            var created = new DitProject
            {
                Name = name,
                ShootDayNumber = dayNum,
                LastShootDateIso = string.IsNullOrWhiteSpace(EditProjectShootDayDateIso) ? DateTime.Now.ToString("yyyy-MM-dd") : EditProjectShootDayDateIso.Trim(),
                ProductionCompany = EditProjectProduction?.Trim() ?? string.Empty,
                Client = EditProjectClient?.Trim() ?? string.Empty,
                Director = EditProjectDirector?.Trim() ?? string.Empty,
                Cinematographer = EditProjectDop?.Trim() ?? string.Empty,
                DitOperator = EditProjectOperator?.Trim() ?? string.Empty,
                CustomLogoPath = EditProjectLogoPath?.Trim() ?? string.Empty,
                Notes = EditProjectNotes?.Trim() ?? string.Empty,
                OffloadDestinationRoots = EditProjectOffloadDestinations.ToList(),
                OffloadDestinationVolumeSerials = offloadSerials,
                OffloadFolderTemplate = OffloadFolderTemplate?.Trim() ?? string.Empty,
                OffloadRenameRules = OffloadRenameRules.ToList(),
                CustomAutofillFields = EditCustomAutofillFields.ToList(),
                OffloadVerificationMode = EditProjectOffloadVerificationMode,
                OffloadVerifyTiming = OffloadVerificationTiming,
                OffloadSkipExistingVerified = OffloadSkipExistingVerified,
                OffloadIgnoreHiddenFiles = OffloadIgnoreHiddenFiles,
                OffloadDoubleVerifySource = EditProjectOffloadDoubleVerify,
                OffloadAutoEjectSource = EditProjectOffloadAutoEject,
                OffloadFakeFormatBeforeEject = EditProjectOffloadFakeFormat,
                OffloadRequireTwoTargetsForFakeFormat = EditProjectOffloadRequireTwoTargets,
                OffloadAllowSubfolderFakeFormat = EditProjectOffloadAllowSubfolderFakeFormat,
                ExcludeMode = excludeMode,
                CustomIgnores = EditProjectCustomIgnores?.Trim() ?? string.Empty,
                WatchdogPolicy = policy,
                ShareState = null
            };
            created.ApplyShootDayScheduleRows(EditProjectShootDays);
            SaveOffloadAutoProxyToProject(created);

            Projects.Add(created);
            PersistRealProjects();
            ActiveProject = created;
            ShowProfilesBanner($"Created and switched to project '{created.Name}'.");
            return true;
        }

        public bool TryDeleteEditingProject()
        {
            if (string.IsNullOrEmpty(_editingProjectId) ||
                string.Equals(_editingProjectId, NoProjectId, StringComparison.OrdinalIgnoreCase) ||
                Projects.Count(p => !IsNoProject(p)) <= 1)
                return false;

            var target = Projects.FirstOrDefault(p => p.ProjectId == _editingProjectId && !IsNoProject(p));
            if (target == null) return false;

            // Safely convert any project-linked SyncProfiles into Global so no sync configuration is lost
            bool profilesModified = false;
            foreach (var p in _allSyncProfiles.Where(p => string.Equals(p.ProjectId, target.ProjectId, StringComparison.OrdinalIgnoreCase)))
            {
                p.ProjectId = null;
                profilesModified = true;
            }
            if (profilesModified)
            {
                _stateManager.SaveSyncProfiles(_allSyncProfiles);
            }

            Projects.Remove(target);
            PersistRealProjects();
            ActiveProject = Projects.FirstOrDefault(p => !IsNoProject(p)) ?? Projects[0];
            RebuildFilteredProfileLists();
            ShowProfilesBanner($"Deleted project '{target.Name}' (any linked Sync Profiles were moved to Global).");
            return true;
        }

        private void ClearProjectValidation()
        {
            ProjectValidationError = string.Empty;
            HasProjectValidationError = false;
        }

        // --- NAVIGATION COMMANDS ---
        [RelayCommand]
        private void NavigateTo(string page)
        {
            if (page == "Offload" && !HasRealActiveProject)
            {
                ShowGlobalStatus("Offload Media requires an active project — select a project at the top or click '+' to create one.");
                return;
            }

            IsOffloadViewVisible = (page == "Offload");
            IsProfilesViewVisible = (page == "Profiles");
            IsReportsViewVisible = (page == "Reports");
            IsCloudViewVisible = (page == "Cloud");
            IsProxyViewVisible = (page == "Proxy");
        }

        [RelayCommand]
        private async Task RefreshWorkspaceAsync()
        {
            OnHardwareVolumesChanged();
            CheckActiveProjectDateRollover();
            RebuildFilteredProfileLists();
            ReloadTransferHistory();

            if (IsDryRunPreviewOpen && ActiveDryRunProfile != null && !IsAnalyzingDryRun)
            {
                await AnalyzeDryRunAsync(ActiveDryRunProfile);
                return;
            }

            string stamp = DateTime.Now.ToString("HH:mm:ss");
            ShowProfilesBanner($"↻ Refreshed volumes and folder statuses ({stamp}).");
            ShowHardwareBanner($"Refreshed {ActiveVolumes.Count} volume(s) at {stamp}.");
        }

        private void ShowProfilesSubView(string mode)
        {
            IsProfileListOpen = (mode == "List");
            IsProfileEditorOpen = (mode == "Editor");
            IsDryRunPreviewOpen = (mode == "DryRun");
        }

        // --- SETTINGS MODAL COMMANDS ---
        [RelayCommand]
        private void OpenSettings()
        {
            var settings = _stateManager.LoadSettings();
            SettingsOperatorName = settings.OperatorName ?? string.Empty;
            SettingsKeepWatchdogsOnSwitch = settings.KeepProjectWatchdogsActiveOnSwitch;
            SettingsRequireSyncConfirmation = settings.RequireSyncConfirmation;
            SettingsEnableAudioChimes = settings.EnableAudioChimes;
            SettingsCloseMinimizes = settings.CloseMinimizes;
            SettingsRunOnWindowsStartup = settings.RunOnWindowsStartup || WindowsStartupManager.IsRunOnStartupEnabled();
            SettingsDefaultHashAlgo = MatchVerificationOption(settings.DefaultHashAlgo);
            SettingsHashRetries = string.IsNullOrWhiteSpace(settings.HashRetries) ? "3" : settings.HashRetries;
            SettingsPartialFilePolicy = FormatPartialFilePolicy(settings.PartialFileOnCancel);
            SettingsBitrateThreshold = string.IsNullOrWhiteSpace(settings.BitrateThreshold) ? "12" : settings.BitrateThreshold;
            SettingsGlobalIgnores = settings.GlobalIgnores;
            SettingsHeavyExts = settings.HeavyExts;
            LoadAppearanceSettingsIntoEditor(settings.Theme);

            RequestOpenSettings?.Invoke();
        }

        [RelayCommand]
        private void SaveAppSettings()
        {
            var settings = _stateManager.LoadSettings();
            settings.OperatorName = SettingsOperatorName?.Trim() ?? string.Empty;
            settings.KeepProjectWatchdogsActiveOnSwitch = SettingsKeepWatchdogsOnSwitch;
            settings.RequireSyncConfirmation = SettingsRequireSyncConfirmation;
            settings.EnableAudioChimes = SettingsEnableAudioChimes;
            settings.CloseMinimizes = SettingsCloseMinimizes;
            settings.RunOnWindowsStartup = SettingsRunOnWindowsStartup;
            settings.DefaultHashAlgo = SettingsDefaultHashAlgo;
            WindowsStartupManager.SetRunOnStartup(SettingsRunOnWindowsStartup);
            settings.HashRetries = int.TryParse(SettingsHashRetries, out int r) && r > 0 ? Math.Min(r, 10).ToString() : "3";
            settings.PartialFileOnCancel = ResolveSelectedPartialFilePolicy();
            settings.BitrateThreshold = double.TryParse(SettingsBitrateThreshold?.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double mbps) && mbps >= 1
                ? Math.Min(mbps, 500).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
                : "12";
            settings.GlobalIgnores = SettingsGlobalIgnores?.Trim() ?? string.Empty;
            settings.HeavyExts = SettingsHeavyExts?.Trim() ?? string.Empty;
            settings.Theme = BuildThemeSettingsFromEditor();

            _stateManager.SaveSettings(settings);
            AppThemeService.Instance.ApplySettings(settings.Theme);
            RefreshHeaderThemeSwitchState();
            OperatorName = settings.OperatorName;
            ShowProfilesBanner("Saved global suite settings.");
        }

        public bool ShouldMinimizeToTrayOnClose() => _stateManager.LoadSettings().CloseMinimizes;

        // --- HARDWARE BAY COMMANDS ---

        private void OnHardwareVolumesChanged()
        {
            RefreshHardwareStatus();
            RemapSavedProfilesToActiveVolumes();
            foreach (var p in _allSyncProfiles) p.RefreshComputedStatuses();

            // Notify active Watchdogs so any newly connected offline folder automatically triggers a sync check!
            int watchdogChecks = _watchdogManager.RefreshMonitoredPeers(_allSyncProfiles);
            if (watchdogChecks > 0)
            {
                ShowProfilesBanner($"Offline folder came online — Watchdog queued {watchdogChecks} automatic sync check(s).");
            }

            int resumed = _pipelineManager.ResumeHardwareWaitJobs(job =>
            {
                if (job.MultiPeerProfile != null)
                {
                    int onlineCount = job.MultiPeerProfile.PeerFolders.Count(Directory.Exists);
                    return onlineCount >= 2;
                }

                job.SideA = _volumeManager.ResolvePathBySerial(job.SideA, job.SideAVolumeSerial);
                job.SideB = _volumeManager.ResolvePathBySerial(job.SideB, job.SideBVolumeSerial);
                string? rootA = Path.GetPathRoot(job.SideA);
                string? rootB = Path.GetPathRoot(job.SideB);
                return !string.IsNullOrEmpty(rootA) && Directory.Exists(rootA) &&
                       !string.IsNullOrEmpty(rootB) && Directory.Exists(rootB);
            });

            if (resumed > 0)
            {
                ShowHardwareBanner($"Drive reconnected — resumed {resumed} waiting transfer(s).");
            }
        }

        private readonly List<TransferRecord> _rawDiskTransferRecords = new();
        private bool _hasLoadedTransferHistoryOnce = false;
        private int _hardwareRefreshVersion;

        private void RefreshHardwareStatus() => _ = RefreshHardwareStatusAsync();

        private async Task RefreshHardwareStatusAsync()
        {
            int version = System.Threading.Interlocked.Increment(ref _hardwareRefreshVersion);
            var activeDrives = await Task.Run(() => _volumeManager.GetActiveDrives());
            if (version != _hardwareRefreshVersion) return;

            Dispatcher.UIThread.Post(() =>
            {
                HardwareStatus = $"HARDWARE BAY ({activeDrives.Count})";

                ActiveVolumes.Clear();
                foreach (var drive in activeDrives)
                {
                    drive.IsBusyInTransfer = _pipelineManager.IsDriveRootInUse(drive.LastKnownLetter);
                    ActiveVolumes.Add(drive);
                }

                UpdateVolumeProjectHighlightsAndGrouping();
            });
        }

        public void UpdateVolumeProjectHighlightsAndGrouping()
        {
            ProjectVolumes.Clear();
            OtherVolumes.Clear();

            foreach (var vol in ActiveVolumes)
            {
                string normRoot = vol.LastKnownLetter.TrimEnd('\\') + "\\";
                int usageCount = 0;

                foreach (var profile in ProjectSyncProfiles)
                {
                    bool serialMatch = !string.IsNullOrWhiteSpace(vol.Serial) &&
                                       vol.Serial != "UNKNOWN" &&
                                       profile.PeerVolumeSerials.Values.Any(s => string.Equals(s, vol.Serial, StringComparison.OrdinalIgnoreCase));

                    bool pathMatch = profile.PeerFolders.Any(f =>
                        !string.IsNullOrWhiteSpace(f) &&
                        f.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase));

                    if (serialMatch || pathMatch) usageCount++;
                }

                vol.ActiveProjectUsageCount = usageCount;
                vol.IsUsedInActiveProject = usageCount > 0;

                if (vol.IsUsedInActiveProject)
                    ProjectVolumes.Add(vol);
                else
                    OtherVolumes.Add(vol);
            }

            HasProjectVolumes = ProjectVolumes.Count > 0;
            OtherVolumesHeader = HasProjectVolumes ? "OTHER MOUNTED DRIVES" : "MOUNTED DRIVES";
            PartitionHardwareBayVolumes();
            OnPropertyChanged(nameof(HeaderTargetsStatusText));
            OnPropertyChanged(nameof(HeaderTargetsStatusColor));
        }

        public void SetVolumeTapeColor(VolumeEntity? volume, string hexColor)
        {
            if (volume == null) return;
            _volumeManager.UpdateVolumeAppearance(volume, roleTag: null, tapeColorHex: hexColor);
        }

        public void SetVolumeRoleTag(VolumeEntity? volume, string roleTag)
        {
            if (volume == null) return;
            _volumeManager.UpdateVolumeAppearance(volume, roleTag: roleTag, tapeColorHex: null);
        }

        public void ReorderVolumes(string sourceHybridKey, string targetHybridKey)
        {
            if (string.IsNullOrWhiteSpace(sourceHybridKey) ||
                string.IsNullOrWhiteSpace(targetHybridKey) ||
                string.Equals(sourceHybridKey, targetHybridKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            int fromIndex = -1, toIndex = -1;
            for (int i = 0; i < ActiveVolumes.Count; i++)
            {
                if (string.Equals(ActiveVolumes[i].HybridKey, sourceHybridKey, StringComparison.OrdinalIgnoreCase))
                    fromIndex = i;
                if (string.Equals(ActiveVolumes[i].HybridKey, targetHybridKey, StringComparison.OrdinalIgnoreCase))
                    toIndex = i;
            }

            if (fromIndex < 0 || toIndex < 0 || fromIndex == toIndex) return;

            ActiveVolumes.Move(fromIndex, toIndex);
            _volumeManager.SaveVolumeSortOrder(ActiveVolumes.ToList());
            UpdateVolumeProjectHighlightsAndGrouping();
        }

        private void UpdateVolumeBusyLocks()
        {
            foreach (var drive in ActiveVolumes)
            {
                string normRoot = drive.LastKnownLetter.TrimEnd('\\') + "\\";
                bool mhlUsingDrive = IsMhlVerifying && !string.IsNullOrWhiteSpace(MhlVerifyFolderPath) &&
                                     MhlVerifyFolderPath.Contains(normRoot, StringComparison.OrdinalIgnoreCase);

                drive.IsBusyInTransfer =
                    _pipelineManager.IsDriveRootInUse(drive.LastKnownLetter) ||
                    _proxyEngine.IsDriveRootInUse(drive.LastKnownLetter) ||
                    mhlUsingDrive;
            }
        }

        private void RemapSavedProfilesToActiveVolumes()
        {
            bool anyRemapped = false;
            var active = ActiveVolumes.ToList();

            foreach (var p in _allSyncProfiles)
            {
                p.EnsurePeersMigrated();
                bool changed = false;
                var updatedPeers = new List<string>();
                var updatedSerials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var peer in p.PeerFolders)
                {
                    p.PeerVolumeSerials.TryGetValue(peer, out string? serial);
                    string resolved = VolumeManager.RemapPathRoot(peer, serial, active);
                    if (!string.Equals(resolved, peer, StringComparison.OrdinalIgnoreCase))
                    {
                        changed = true;
                        anyRemapped = true;
                    }
                    updatedPeers.Add(resolved);
                    if (!string.IsNullOrWhiteSpace(serial))
                    {
                        updatedSerials[resolved] = serial;
                    }
                }

                if (changed)
                {
                    p.PeerFolders = updatedPeers;
                    p.PeerVolumeSerials = updatedSerials;
                }
                p.RefreshComputedStatuses();
            }

            if (anyRemapped)
            {
                _stateManager.SaveSyncProfiles(_allSyncProfiles);
                ShowProfilesBanner("Remapped profile paths automatically via hardware drive IDs.");
            }
        }

        [RelayCommand]
        private void ToggleEditVolumeLabel(VolumeEntity? volume)
        {
            if (volume == null) return;
            volume.IsEditingLabel = !volume.IsEditingLabel;
        }

        [RelayCommand]
        private void SaveVolumeLabel(VolumeEntity? volume)
        {
            if (volume == null) return;
            _volumeManager.UpdateCustomLabel(volume, volume.CustomLabel);
            volume.IsEditingLabel = false;
            ShowHardwareBanner($"Saved nickname for {volume.LastKnownLetter}");
        }

        [RelayCommand]
        private async Task EjectVolumeAsync(VolumeEntity? volume)
        {
            if (volume == null || !volume.CanEject) return;

            string normRoot = volume.LastKnownLetter.TrimEnd('\\') + "\\";
            foreach (var p in _allSyncProfiles.Where(p => p.IsWatchdogActive && p.PeerFolders.Any(f => f.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))))
            {
                _watchdogManager.StopWatchdog(p.SyncID);
                p.IsWatchdogActive = false;
            }

            ShowHardwareBanner($"Flushing caches & safely removing {volume.LastKnownLetter}...");
            string letter = volume.LastKnownLetter;

            var result = await Task.Run(() => _safeEjector.EjectVolume(letter));
            ShowHardwareBanner(result.Message);

            await Task.Delay(400);
            RefreshHardwareStatus();
            foreach (var p in _allSyncProfiles) p.RefreshComputedStatuses();
        }

        // --- GROUPED & FILTERED SYNC PROFILES (OPTION A) ---

        private void LoadSavedProfiles()
        {
            var profiles = _stateManager.LoadSyncProfiles();
            bool migrated = false;
            _allSyncProfiles.Clear();
            var appSettings = _stateManager.LoadSettings();
            int autoStartedWatchdogs = 0;

            foreach (var p in profiles)
            {
                int before = p.PeerFolders.Count;
                p.EnsurePeersMigrated();
                if (before == 0 && p.PeerFolders.Count > 0) migrated = true;

                // Auto-restore Watchdogs that were enabled so background/startup syncs run immediately!
                if (p.WatchdogAutoStart && p.PeerFolders.Count > 0)
                {
                    var ownerProj = !p.IsGlobal
                        ? Projects.FirstOrDefault(pr => string.Equals(pr.ProjectId, p.ProjectId, StringComparison.OrdinalIgnoreCase))
                        : null;
                    var ignores = ScannerOptions.ResolveEffectiveIgnores(appSettings, ownerProj, p);
                    p.IsWatchdogActive = _watchdogManager.ToggleWatchdog(p, ignores);
                    if (p.IsWatchdogActive) autoStartedWatchdogs++;
                }
                else
                {
                    p.IsWatchdogActive = _watchdogManager.IsWatching(p.SyncID);
                }

                p.RefreshComputedStatuses();
                _allSyncProfiles.Add(p);
            }

            if (autoStartedWatchdogs > 0)
            {
                ShowGlobalStatus($"Background Watchdog auto-started for {autoStartedWatchdogs} Sync Profile(s).");
            }

            if (migrated)
            {
                _stateManager.SaveSyncProfiles(_allSyncProfiles);
            }
        }

        [RelayCommand]
        private void SetProfileScopeFilter(string filter)
        {
            ProfileScopeFilter = filter;
            IsFilterAll = filter == "All";
            IsFilterProject = filter == "Project";
            IsFilterGlobal = filter == "Global";
            ShowProjectSyncSection = filter == "All" || filter == "Project";
            ShowGlobalSyncSection = filter == "All" || filter == "Global";
        }

        private void RebuildFilteredProfileLists()
        {
            string? activeId = IsNoProject(ActiveProject) ? null : ActiveProject?.ProjectId;

            ProjectSyncProfiles.Clear();
            GlobalSyncProfiles.Clear();

            foreach (var p in _allSyncProfiles)
            {
                if (p.IsGlobal)
                {
                    GlobalSyncProfiles.Add(p);
                }
                else if (!string.IsNullOrEmpty(activeId) &&
                         string.Equals(p.ProjectId, activeId, StringComparison.OrdinalIgnoreCase))
                {
                    ProjectSyncProfiles.Add(p);
                }
            }

            HasNoProjectSyncs = ProjectSyncProfiles.Count == 0;
            HasNoGlobalSyncs = GlobalSyncProfiles.Count == 0;
            UpdateVolumeProjectHighlightsAndGrouping();
        }

        [RelayCommand]
        private void StartNewProfile()
        {
            ResetProfileBuilderForm();
            ResetSyncAutoProxyEditor();
            NavigateTo("Profiles");
            ShowProfilesSubView("Editor");
        }

        [RelayCommand]
        private void EditProfile(SyncProfile? profile)
        {
            if (profile == null) return;
            profile.EnsurePeersMigrated();

            _editingProfileId = profile.SyncID;
            ProfileBuilderTitle = "EDIT MULTI-FOLDER SYNC PROFILE";
            ProfileBuilderSaveText = "Save Profile Changes";
            ClearBuilderValidation();

            ProfileName = profile.Name;
            SelectedEditorScopeOption = profile.IsGlobal ? EditorScopeOptions[1] : EditorScopeOptions[0];
            EditorPeerPaths.Clear();
            foreach (var peer in profile.PeerFolders)
            {
                EditorPeerPaths.Add(peer);
            }

            SelectedVerificationMode = MatchVerificationOption(profile.VerificationMode);
            EditorIncludeHeavyMedia = profile.IncludeHeavyMedia;
            EditorIncludeProxies = profile.IncludeProxies;
            EditorIncludeOtherFiles = profile.IncludeOtherFiles;
            SelectedProfileExcludeModeOption = profile.IgnoreMode == ExcludeRuleMode.Override
                ? ProfileExcludeModeOptions[1]
                : ProfileExcludeModeOptions[0];
            CustomIgnorePatterns = profile.Ignore ?? string.Empty;
            LoadSyncAutoProxyEditor(profile);

            NavigateTo("Profiles");
            ShowProfilesSubView("Editor");
        }

        [RelayCommand]
        private void CancelProfileEditor()
        {
            ResetProfileBuilderForm();
            ShowProfilesSubView("List");
        }

        public void AddPeerFolderToEditor(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;

            try
            {
                string candidate = Path.GetFullPath(rawPath.Trim());
                if (File.Exists(candidate))
                {
                    candidate = Path.GetDirectoryName(candidate) ?? candidate;
                }

                string? root = Path.GetPathRoot(candidate);
                if (!string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = Path.TrimEndingDirectorySeparator(candidate);
                }

                if (!EditorPeerPaths.Any(existing => string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    EditorPeerPaths.Add(candidate);
                    ClearBuilderValidation();
                }
            }
            catch (Exception ex)
            {
                SetBuilderValidation($"Could not add '{rawPath}': {ex.Message}");
            }
        }

        [RelayCommand]
        private async Task RemovePeerFolderAsync(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                "Remove synced folder?",
                $"Remove '{path}' from this Sync Profile?\n\nExisting files in the folder will not be deleted.",
                "Remove");
            if (!ok) return;

            var match = EditorPeerPaths.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            if (match != null) EditorPeerPaths.Remove(match);
        }

        [RelayCommand]
        private void OpenFolderInExplorer(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                string fullPath = Path.GetFullPath(path);
                if (!Directory.Exists(fullPath))
                {
                    ShowProfilesBanner($"Cannot open '{fullPath}': folder is currently offline or does not exist.");
                    return;
                }

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = OperatingSystem.IsWindows() ? "explorer.exe"
                        : OperatingSystem.IsMacOS() ? "open"
                        : "xdg-open",
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(fullPath);
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                ShowProfilesBanner($"Could not open folder: {ex.Message}");
            }
        }

        [RelayCommand]
        private void SaveSyncProfile()
        {
            ClearBuilderValidation();

            string trimmedName = ProfileName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmedName))
            {
                SetBuilderValidation("Please enter a profile name.");
                return;
            }

            if (EditorPeerPaths.Count < 2)
            {
                SetBuilderValidation("Please add at least 2 folders or drives to synchronize together.");
                return;
            }

            if (!EditorIncludeHeavyMedia && !EditorIncludeProxies && !EditorIncludeOtherFiles)
            {
                SetBuilderValidation("Please enable at least one content type (Heavy Media, Proxies, or Project/Other).");
                return;
            }

            var cleanedPeers = EditorPeerPaths.ToList();
            for (int i = 0; i < cleanedPeers.Count; i++)
            {
                for (int j = i + 1; j < cleanedPeers.Count; j++)
                {
                    if (MasterSyncController.ArePathsOverlapping(cleanedPeers[i], cleanedPeers[j]))
                    {
                        SetBuilderValidation($"'{cleanedPeers[i]}' and '{cleanedPeers[j]}' overlap (one folder is nested inside the other).");
                        return;
                    }
                }
            }

            var peerSerials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var peer in cleanedPeers)
            {
                string s = _volumeManager.GetSerialForPath(peer);
                if (!string.IsNullOrWhiteSpace(s)) peerSerials[peer] = s;
            }

            string? assignedProjectId = (SelectedEditorScopeOption == EditorScopeOptions[1] || IsNoProject(ActiveProject))
                ? null
                : ActiveProject?.ProjectId;

            var profileIgnoreMode = SelectedProfileExcludeModeOption == ProfileExcludeModeOptions[1]
                ? ExcludeRuleMode.Override
                : ExcludeRuleMode.InheritAndAdd;

            if (!string.IsNullOrEmpty(_editingProfileId))
            {
                var existing = _allSyncProfiles.FirstOrDefault(p => p.SyncID == _editingProfileId);
                if (existing != null)
                {
                    bool wasWatching = _watchdogManager.IsWatching(existing.SyncID);
                    if (wasWatching) _watchdogManager.StopWatchdog(existing.SyncID);

                    existing.Name = trimmedName;
                    existing.ProjectId = assignedProjectId;
                    existing.PeerFolders = cleanedPeers;
                    existing.PeerVolumeSerials = peerSerials;
                    existing.SourceFolder = string.Empty;
                    existing.DestinationFolders = new List<string>();
                    existing.VerificationMode = SelectedVerificationMode;
                    existing.IncludeHeavyMedia = EditorIncludeHeavyMedia;
                    existing.IncludeProxies = EditorIncludeProxies;
                    existing.IncludeOtherFiles = EditorIncludeOtherFiles;
                    existing.ProxyMode = existing.ContentFilterSummary;
                    existing.IgnoreMode = profileIgnoreMode;
                    existing.Ignore = CustomIgnorePatterns?.Trim() ?? string.Empty;
                    ApplySyncAutoProxyEditor(existing);
                    existing.RefreshComputedStatuses();

                    _stateManager.SaveSyncProfiles(_allSyncProfiles);

                    if (wasWatching)
                    {
                        var appSettings = _stateManager.LoadSettings();
                        var ownerProj = !existing.IsGlobal
                            ? Projects.FirstOrDefault(pr => string.Equals(pr.ProjectId, existing.ProjectId, StringComparison.OrdinalIgnoreCase))
                            : null;
                        var ignores = ScannerOptions.ResolveEffectiveIgnores(appSettings, ownerProj, existing);
                        existing.IsWatchdogActive = _watchdogManager.ToggleWatchdog(existing, ignores);
                    }

                    RebuildFilteredProfileLists();
                    ShowProfilesBanner($"Updated profile '{existing.Name}'.");
                    ResetProfileBuilderForm();
                    ShowProfilesSubView("List");
                    return;
                }
            }

            var newProfile = new SyncProfile
            {
                Name = trimmedName,
                ProjectId = assignedProjectId,
                PeerFolders = cleanedPeers,
                PeerVolumeSerials = peerSerials,
                VerificationMode = SelectedVerificationMode,
                IncludeHeavyMedia = EditorIncludeHeavyMedia,
                IncludeProxies = EditorIncludeProxies,
                IncludeOtherFiles = EditorIncludeOtherFiles,
                IgnoreMode = profileIgnoreMode,
                Ignore = CustomIgnorePatterns?.Trim() ?? string.Empty,
                HashRetries = 3
            };

            newProfile.ProxyMode = newProfile.ContentFilterSummary;
            ApplySyncAutoProxyEditor(newProfile);
            _allSyncProfiles.Add(newProfile);
            _stateManager.SaveSyncProfiles(_allSyncProfiles);
            RebuildFilteredProfileLists();
            ShowProfilesBanner($"Created {(newProfile.IsGlobal ? "global" : "project")} profile '{newProfile.Name}'.");

            ResetProfileBuilderForm();
            ShowProfilesSubView("List");
        }

        // --- DRY RUN PREVIEW WORKFLOW ---

        [RelayCommand]
        private async Task AnalyzeDryRunAsync(SyncProfile? profile)
        {
            if (profile == null || IsAnalyzingDryRun) return;

            RemapSavedProfilesToActiveVolumes();
            profile.RefreshComputedStatuses();

            IsAnalyzingDryRun = true;
            ShowProfilesBanner($"Scanning folders for '{profile.Name}' (Dry Run)...");

            try
            {
                var plan = await Task.Run(() => _multiSyncEngine.BuildSyncPlan(profile));
                _pendingDryRunConfirmations.Clear();
                _dryRunBatchTotal = 0;
                _dryRunBatchCurrent = 0;
                OpenBoard24SyncPreflight(profile, plan, "DRY-RUN PREFLIGHT");
                ShowProfilesBanner($"Sync Preflight ready for '{profile.Name}'.");
            }
            finally
            {
                IsAnalyzingDryRun = false;
            }
        }

        [RelayCommand]
        private void CloseDryRunPreview()
        {
            AdvanceDryRunQueueOrClose();
        }

        [RelayCommand]
        private void SkipAllPendingDryRuns()
        {
            _pendingDryRunConfirmations.Clear();
            AdvanceDryRunQueueOrClose();
            ShowGlobalStatus("Skipped all remaining startup sync prompts.");
        }

        [RelayCommand]
        private void ExecuteApprovedDryRun()
        {
            if (ActiveDryRunProfile == null || ActiveDryRunPlan == null || !ActiveDryRunPlan.CanExecute)
                return;

            EnqueueMultiFolderSync(ActiveDryRunProfile, ActiveDryRunPlan);
            AdvanceDryRunQueueOrClose();
        }

        [RelayCommand]
        private void ToggleWatchdog(SyncProfile? profile)
        {
            if (profile == null) return;
            profile.EnsurePeersMigrated();

            if (!_watchdogManager.IsWatching(profile.SyncID) && profile.PeerFolders.Count == 0)
            {
                profile.IsWatchdogActive = false;
                ShowProfilesBanner($"Cannot start Watchdog for '{profile.Name}': No folders configured.");
                return;
            }

            var appSettings = _stateManager.LoadSettings();
            var ownerProj = !profile.IsGlobal
                ? Projects.FirstOrDefault(pr => string.Equals(pr.ProjectId, profile.ProjectId, StringComparison.OrdinalIgnoreCase))
                : null;
            var ignores = ScannerOptions.ResolveEffectiveIgnores(appSettings, ownerProj, profile);

            bool isNowWatching = _watchdogManager.ToggleWatchdog(profile, ignores);
            profile.IsWatchdogActive = isNowWatching;
            profile.WatchdogAutoStart = isNowWatching;
            _stateManager.SaveSyncProfiles(_allSyncProfiles);

            int onlineCount = profile.PeerFolders.Count(Directory.Exists);
            ShowProfilesBanner(isNowWatching
                ? $"Watchdog ON for '{profile.Name}' ({onlineCount}/{profile.PeerFolders.Count} online — auto-checks when offline folders connect)."
                : $"Watchdog OFF for '{profile.Name}'.");
        }

        [RelayCommand]
        private async Task DeleteProfileAsync(SyncProfile? profile)
        {
            if (profile == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Delete Sync Profile \"{profile.Name}\"?",
                $"Stop Watchdog and permanently delete Sync Profile \"{profile.Name}\"?\n\nExisting files in the synced folders will not be deleted.",
                "Delete Profile");
            if (!ok) return;

            _watchdogManager.StopWatchdog(profile.SyncID);
            profile.IsWatchdogActive = false;

            _allSyncProfiles.Remove(profile);
            _stateManager.SaveSyncProfiles(_allSyncProfiles);
            RebuildFilteredProfileLists();
            ShowProfilesBanner($"Deleted profile '{profile.Name}'.");
        }

        [RelayCommand]
        private async Task SyncNowAsync(SyncProfile? profile)
        {
            if (profile == null) return;

            RemapSavedProfilesToActiveVolumes();
            profile.RefreshComputedStatuses();
            ShowProfilesBanner($"Scanning '{profile.Name}' for Sync Preflight...");
            var plan = await Task.Run(() => _multiSyncEngine.BuildSyncPlan(profile));

            if (plan.CanExecute)
            {
                // Board 24: Every manual Sync opens the mandatory Sync Preflight modal before running
                OpenBoard24SyncPreflight(profile, plan);
            }
            else if (string.IsNullOrEmpty(plan.ErrorMessage))
            {
                ShowProfilesBanner($"All online folders for '{profile.Name}' are already in sync.");
            }
            else
            {
                ShowProfilesBanner($"Cannot sync '{profile.Name}': {plan.ErrorMessage}");
            }
        }

        private void SyncNow(SyncProfile? profile) => _ = SyncNowAsync(profile);

        private void EnqueueMultiFolderSync(SyncProfile profile, MultiSyncPlan? precomputedPlan, int followUpPassNumber = 0)
        {
            RemapSavedProfilesToActiveVolumes();
            profile.EnsurePeersMigrated();
            profile.RefreshComputedStatuses();

            int onlineCount = profile.PeerFolders.Count(Directory.Exists);
            if (onlineCount < 2)
            {
                ShowProfilesBanner($"Cannot sync '{profile.Name}': At least 2 folders must be online ({onlineCount} of {profile.PeerFolders.Count} online).");
                return;
            }

            HasActiveTransfer = true;

            // Tag job with originating project (or Global) so the global pipeline always logs to the right project
            var ownerProject = !profile.IsGlobal
                ? Projects.FirstOrDefault(p => string.Equals(p.ProjectId, profile.ProjectId, StringComparison.OrdinalIgnoreCase)) ?? ActiveProject
                : null;

            var job = new SyncJob
            {
                Name = $"{profile.Name} ({onlineCount} folders • Smart Mirror)",
                MultiPeerProfile = profile,
                PrecomputedPlan = precomputedPlan,
                ProjectId = ownerProject?.ProjectId ?? string.Empty,
                ProjectName = ownerProject?.Name ?? "Global",
                ShootDay = ownerProject?.ShootDayDisplay ?? string.Empty,
                VerificationMode = profile.VerificationMode,
                ProxyMode = profile.ProxyMode,
                Ignore = profile.Ignore,
                HashRetries = profile.HashRetries > 0 ? profile.HashRetries : 3,
                FollowUpPassNumber = followUpPassNumber,
                Status = SyncJobStatus.Queued
            };

            _pipelineManager.Enqueue(job);
            if (!profile.IsGlobal) ConfirmActiveProjectShootDayIfPending();
            RefreshPipelineUI();
            UpdateVolumeBusyLocks();
        }

        // --- GLOBAL PIPELINE & TRANSFER CONTROLS ---

        [RelayCommand]
        private void TogglePauseActiveJob()
        {
            IsTransferPaused = !IsTransferPaused;
            if (IsTransferPaused)
            {
                _pauseGate.Pause();
                PauseButtonText = "▶ Resume";
                CurrentActionText = "PAUSED:";
            }
            else
            {
                _pauseGate.Resume();
                PauseButtonText = "⏸ Pause";
                CurrentActionText = "Resuming...";
            }
        }

        [RelayCommand]
        private void CancelActiveJob() => _activeTransferCts?.Cancel();

        [RelayCommand]
        private void MoveJobUp(SyncJob? job) { if (job != null) _pipelineManager.MoveUp(job.Id); }

        [RelayCommand]
        private void MoveJobDown(SyncJob? job) { if (job != null) _pipelineManager.MoveDown(job.Id); }

        [RelayCommand]
        private void CancelQueuedJob(SyncJob? job) { if (job != null) _pipelineManager.Cancel(job.Id); }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.CancellationTokenSource> _activeJobCtsById = new();

        private async Task ProcessPipelineAsync()
        {
            var lifetimeToken = _lifetimeCts.Token;
            while (!lifetimeToken.IsCancellationRequested)
            {
                try
                {
                    bool launchedAny = false;
                    // Launch up to 4 non-overlapping jobs concurrently (Offloads, Multi-Folder Syncs & Verifications!)
                    while (!lifetimeToken.IsCancellationRequested)
                    {
                        var job = _pipelineManager.TryDequeueNextConcurrentJob(maxConcurrentJobs: 4);
                        if (job == null) break;
                        launchedAny = true;
                        _ = Task.Run(() => RunSinglePipelineJobAsync(job, lifetimeToken), lifetimeToken);
                    }

                    if (!launchedAny)
                    {
                        await Task.Delay(350, lifetimeToken);
                    }
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception loopEx)
                {
                    Console.WriteLine($"[Pipeline Supervisor] Recovered from unexpected error: {loopEx.Message}");
                    try { await Task.Delay(1000, lifetimeToken); } catch { break; }
                }
            }
        }

        private async Task RunSinglePipelineJobAsync(SyncJob job, System.Threading.CancellationToken lifetimeToken)
        {
            var syncController = new MasterSyncController();
            var pipelineEta = new EtaEstimator(0.25);
            var pipelineSw = new System.Diagnostics.Stopwatch();
            var cts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            _activeJobCtsById[job.Id] = cts;
            _activeTransferCts = cts;

            var progress = new Progress<JobProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    string speedOnly = p.SpeedMegabytesPerSecond >= 1000
                        ? $"{p.SpeedMegabytesPerSecond / 1024.0:F2} GB/s"
                        : $"{p.SpeedMegabytesPerSecond:F0} MB/s";

                    job.LiveProgressPercent = p.Percentage;
                    bool isVerifyNotDone = p.CurrentAction.Contains("Copied, not verified", StringComparison.OrdinalIgnoreCase);
                    job.LivePhaseBadge = isVerifyNotDone
                        ? "Copied, not verified"
                        : $"{p.CurrentAction.TrimEnd(':')} {p.Percentage:F0}%";
                    job.LivePhaseBadgeColor = isVerifyNotDone ? "#F59E0B" : "#10B981";
                    bool isScanningPhase = p.TotalBytes <= 0 ||
                        (!string.IsNullOrWhiteSpace(p.CurrentAction) && p.CurrentAction.Contains("Scan", StringComparison.OrdinalIgnoreCase));
                    job.UpdateTelemetry(
                        p.BytesCompleted,
                        p.TotalBytes,
                        p.SpeedMegabytesPerSecond,
                        p.FilesCompleted,
                        p.TotalFiles,
                        p.CurrentFileName,
                        IsTransferPaused && job == CurrentJob,
                        isScanningPhase);

                    job.LivePhaseBadge = isScanningPhase
                        ? "Scanning"
                        : (!string.IsNullOrWhiteSpace(p.CurrentAction) && p.CurrentAction.Contains("Verif", StringComparison.OrdinalIgnoreCase)
                            ? "Verifying"
                            : "Copying");
                    job.LiveDetailLine = job.LiveFactsLine;
                    RefreshCombinedDockTelemetry();

                    if (!IsTransferPaused && ReferenceEquals(CurrentJob, job))
                    {
                        CurrentJobProgress = p.Percentage;
                        CurrentJobSpeed = speedOnly;
                        var smoothedEta = pipelineEta.UpdateAndEstimate(p.BytesCompleted, p.TotalBytes, pipelineSw.Elapsed)
                                          ?? p.EstimatedRemaining;
                        CurrentJobEta = EtaEstimator.FormatEta(smoothedEta);
                        CurrentJobData = p.FormattedData;
                        CurrentActiveFile = p.CurrentFileName;
                        CurrentActionText = p.CurrentAction;
                    }
                });
            });

            _pauseGate.Resume();
            pipelineEta.Reset();
            pipelineSw.Restart();

            Dispatcher.UIThread.Post(() =>
            {
                job.StartedTimeLabel = DateTime.Now.ToString("HH:mm");
                job.LivePhaseBadge = "Starting…";
                job.LivePhaseBadgeColor = "#93C5FD";
                job.LiveDetailLine = "Preparing transfer...";
                if (CurrentJob == null)
                {
                    CurrentJob = job;
                    CurrentJobOriginText = job.OriginDisplay;
                    CurrentJobProgress = 0;
                    CurrentJobSpeed = "Calculating...";
                    CurrentJobEta = "ETA --";
                    CurrentJobData = "Comparing folder trees...";
                    CurrentActionText = "Analyzing deltas:";
                    CurrentActiveFile = job.Name;
                    IsTransferPaused = false;
                    PauseButtonText = "⏸ Pause";
                }
                RefreshPipelineUI();
                RefreshV12JobsPanel();
                UpdateVolumeBusyLocks();
            });

            string? suppressedProfileId = job.MultiPeerProfile?.SyncID;
            _watchdogManager.SetSyncSuppression(suppressedProfileId, true);

                    var ownerProj = !string.IsNullOrEmpty(job.ProjectId)
                        ? Projects.FirstOrDefault(p => string.Equals(p.ProjectId, job.ProjectId, StringComparison.OrdinalIgnoreCase))
                        : null;

                    var auditRecord = new TransferRecord
                    {
                        JobType = job.OffloadRequest != null ? "Offload" : (job.MultiPeerProfile != null ? "Multi-Folder Sync" : "Sync"),
                        JobName = job.Name,
                        ProfileId = job.MultiPeerProfile?.SyncID ?? string.Empty,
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
                        VerificationMode = job.VerificationMode,
                        StartedUtc = DateTime.UtcNow
                    };

                    SyncUndoJournal? syncUndoJournal = null;
                    try
                    {
                        if (job.OffloadRequest != null)
                        {
                            bool ok = await _offloadEngine.ExecuteOffloadAsync(
                                job.OffloadRequest,
                                progress,
                                cts.Token,
                                _pauseGate,
                                auditRecord);
                            job.Status = ok ? SyncJobStatus.Completed : SyncJobStatus.Failed;
                            if (!ok) auditRecord.Status = "Failed";
                            RecordCompletedOffloadCardCoverage(job.OffloadRequest, auditRecord);
                        }
                        else if (job.MultiPeerProfile != null)
                        {
                            syncUndoJournal = new SyncUndoJournal(job.MultiPeerProfile.SyncID, job.MultiPeerProfile.Name);
                            bool ok = await _multiSyncEngine.ExecuteSyncPlanAsync(
                                job.MultiPeerProfile,
                                job.PrecomputedPlan,
                                progress,
                                cts.Token,
                                _pauseGate,
                                auditRecord,
                                syncUndoJournal);
                            job.Status = ok ? SyncJobStatus.Completed : SyncJobStatus.Failed;
                            if (!ok) auditRecord.Status = "Failed";
                        }
                        else
                        {
                            await syncController.ExecuteJobAsync(job, progress, cts.Token, _pauseGate);
                            auditRecord.Status = job.Status == SyncJobStatus.Completed ? "Completed" : "Failed";
                            auditRecord.CompletedUtc = DateTime.UtcNow;
                            auditRecord.DurationSeconds = Math.Max(0, (auditRecord.CompletedUtc - auditRecord.StartedUtc).TotalSeconds);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        job.Status = SyncJobStatus.Cancelled;
                        auditRecord.Status = "Cancelled";
                        auditRecord.CompletedUtc = DateTime.UtcNow;
                        auditRecord.DurationSeconds = Math.Max(0, (auditRecord.CompletedUtc - auditRecord.StartedUtc).TotalSeconds);

                        if (syncUndoJournal != null)
                        {
                            if (syncUndoJournal.HasChanges)
                            {
                                var capturedJournal = syncUndoJournal;
                                Dispatcher.UIThread.Post(() =>
                                {
                                    // Clean up any older unacted journal before replacing
                                    if (_pendingAbortedSyncJournal != null && _pendingAbortedSyncJournal != capturedJournal)
                                    {
                                        var old = _pendingAbortedSyncJournal;
                                        _ = Task.Run(old.CleanupStaging);
                                    }
                                    _pendingAbortedSyncJournal = capturedJournal;
                                    AbortedSyncPromptTitle = $"SYNC ABORTED — '{capturedJournal.ProfileName}'";
                                    AbortedSyncPromptDetails = $"{capturedJournal.SummaryText}. Undo all changes and restore staged deleted files?";
                                    HasAbortedSyncUndoPrompt = true;
                                    ShowGlobalStatus($"Sync aborted for '{capturedJournal.ProfileName}' — choose Undo or Keep Partial Changes above.");
                                });
                            }
                            else
                            {
                                syncUndoJournal.CleanupStaging();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Pipeline Error] {ex.Message}");
                        job.Status = SyncJobStatus.Failed;
                        auditRecord.Status = "Failed";
                        auditRecord.CompletedUtc = DateTime.UtcNow;
                        auditRecord.DurationSeconds = Math.Max(0, (auditRecord.CompletedUtc - auditRecord.StartedUtc).TotalSeconds);
                    }
                    finally
                    {
                        _watchdogManager.SetSyncSuppression(suppressedProfileId, false);
                        _pauseGate.Resume();
                        _activeJobCtsById.TryRemove(job.Id, out _);
                        if (ReferenceEquals(_activeTransferCts, cts))
                        {
                            _activeTransferCts = _activeJobCtsById.Values.FirstOrDefault();
                        }
                        cts.Dispose();

                        if (job.Status == SyncJobStatus.Hardware_Wait)
                        {
                            _pipelineManager.MarkJobHardwareWait(job);
                            Dispatcher.UIThread.Post(() =>
                            {
                                job.LivePhaseBadge = "Drive Wait";
                                job.LivePhaseBadgeColor = "#F59E0B";
                                ShowHardwareBanner($"Drive disconnected during '{job.Name}' — waiting for reconnect...");
                            });
                        }
                        else
                        {
                            try { _stateManager.SaveTransferRecord(auditRecord); } catch { }
                            _pipelineManager.CompleteJob(job);
                            Dispatcher.UIThread.Post(() =>
                            {
                                job.LiveProgressPercent = job.Status == SyncJobStatus.Completed ? 100 : job.LiveProgressPercent;
                                job.LivePhaseBadge = job.Status == SyncJobStatus.Completed ? "Verified"
                                    : (job.Status == SyncJobStatus.Cancelled ? "Cancelled" : "Failed");
                                job.LivePhaseBadgeColor = job.Status == SyncJobStatus.Completed ? "#10B981" : "#EF4444";
                                job.LiveDetailLine = $"{auditRecord.FilesCopied + auditRecord.FilesUpdated} clip(s) • {TransferFileRecord.FormatBytes(auditRecord.TotalBytesTransferred)}";
                            });

                            bool chimesOn = _stateManager.LoadSettings().EnableAudioChimes;
                            if (job.Status == SyncJobStatus.Completed)
                            {
                                AudioChimeService.PlaySuccessChime(chimesOn);

                                // Background pre-warm 4-frame video contact strips & metadata into local NVMe MediaCache
                                // so Daily PDF Reports export in ~1-2 seconds instead of decoding at wrap!
                                var clipsToWarm = auditRecord.Files
                                    .Where(f => f.IsVideoClip && f.ActionKind != "Deleted" && f.ActionKind != "SkippedLocked")
                                    .Select(f => (
                                        FilePath: f.DestinationPaths.FirstOrDefault(File.Exists) ?? (File.Exists(f.SourcePath) ? f.SourcePath : string.Empty),
                                        ContentHash: (string?)f.HashValue))
                                    .Where(x => !string.IsNullOrEmpty(x.FilePath))
                                    .ToList();
                                if (clipsToWarm.Count > 0)
                                {
                                    var warmCache = new FilmrauschDITSuite.IO.Media.MediaCacheService();
                                    var warmProbe = new FilmrauschDITSuite.IO.Media.MediaProbeService();
                                    _ = warmCache.PreWarmClipsAsync(clipsToWarm, warmProbe);
                                }

                                // Auto-increment roll label, persist per-camera memory & strictly ordered Post-Offload Actions (A1, A3, B5)
                                if (job.OffloadRequest != null)
                                {
                                    var req = job.OffloadRequest;
                                    string nextRoll = OffloadTokenResolver.IncrementRollLabel(req.RollLabel);
                                    string retryNote = auditRecord.TotalHashRetries > 0
                                        ? $" ({auditRecord.TotalHashRetries} hash retry/retries recovered)"
                                        : string.Empty;

                                    Dispatcher.UIThread.Post(() =>
                                    {
                                        RecordCameraOffloadMemory(req);
                                        // Bug A1 fix: Reset draft cleanly after a completed offload ONLY if the user
                                        // hasn't already started drafting a different card/camera in the center column!
                                        bool draftMatchesCompletedCard =
                                            string.Equals(OffloadSourcePath, req.SourcePath, StringComparison.OrdinalIgnoreCase);
                                        bool draftMatchesCompletedCamera =
                                            string.Equals(OffloadCameraLabel?.Trim(), req.CameraLabel?.Trim(), StringComparison.OrdinalIgnoreCase);

                                        if (draftMatchesCompletedCard)
                                        {
                                            ClearOffloadSource();
                                        }
                                        if (draftMatchesCompletedCamera)
                                        {
                                            OffloadRollLabel = nextRoll;
                                            OffloadCustomName = string.Empty;
                                        }

                                        ShowGlobalStatus($"Verified offload complete: '{job.Name}'{retryNote} — camera '{req.CameraLabel}' saved (last roll {req.RollLabel}, next {nextRoll}).");
                                    });

                                    // Bug A3 / B5 fix: Strict post-offload order via PostOffloadActionCoordinator:
                                    //   1. All targets verified -> 2. Fake-Format -> 3. Auto-Eject.
                                    //   Eject NEVER runs if Fake-Format was requested and failed or was blocked!
                                    string? srcRoot = null;
                                    try { srcRoot = Path.GetPathRoot(Path.GetFullPath(req.SourcePath)); } catch { }
                                    var srcVol = !string.IsNullOrEmpty(srcRoot)
                                        ? ActiveVolumes.FirstOrDefault(v =>
                                            string.Equals(v.LastKnownLetter.TrimEnd('\\'), srcRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                                        : null;
                                    bool sourceDriveIsRemovableCameraCard = !string.IsNullOrEmpty(srcRoot) &&
                                        (srcVol != null
                                            ? (!srcVol.IsVirtualDrive && srcVol.IsEjectable)
                                            : SafeEjector.CanVolumeBeEjected(srcRoot, new DriveInfo(srcRoot).DriveType, false));

                                    bool hashEnabled = MasterSyncController.ParseVerificationMode(req.VerificationMode) != VerificationMode.None;
                                    var postOutcome = PostOffloadActionCoordinator.Execute(
                                        req,
                                        auditRecord,
                                        hashEnabled,
                                        sourceDriveIsRemovableCameraCard,
                                        runFakeFormat: root =>
                                        {
                                            var ffRes = RunFakeFormatWithAutoElevation(root, req.SourceVolumeSerial, req.ProjectName, req.RollLabel, srcVol);
                                            return (ffRes.Success, ffRes.Message);
                                        },
                                        runSafeEject: root =>
                                        {
                                            var ejectRes = _safeEjector.EjectVolume(root);
                                            return (ejectRes.Success, ejectRes.Message);
                                        });

                                    if (postOutcome.Messages.Count > 0)
                                    {
                                        string combined = string.Join("  •  ", postOutcome.Messages);
                                        // Persist post-offload notes into the audit record so blocked/failed Fake-Format is NEVER silent!
                                        auditRecord.PostOffloadNotes.AddRange(postOutcome.Messages);
                                        try { _stateManager.SaveTransferRecord(auditRecord); } catch { }

                                        Dispatcher.UIThread.Post(() =>
                                        {
                                            ShowGlobalStatus(combined);
                                            RefreshHardwareStatus();
                                        });
                                    }

                                    if (req.AutoGenerateProxies && auditRecord.FilesFailed == 0)
                                    {
                                        EnqueuePostOffloadProxies(req);
                                    }

                                    // Check if any Watchdog-active Sync Profile covers one of the offload destinations
                                    bool requireConfirmPostOffload = _stateManager.LoadSettings().RequireSyncConfirmation;
                                    var activeWatchdogProfiles = _allSyncProfiles.Where(p => p.IsWatchdogActive).ToList();
                                    foreach (var wp in activeWatchdogProfiles)
                                    {
                                        var wpPlan = _multiSyncEngine.BuildSyncPlan(wp);
                                        if (wpPlan.CanExecute)
                                        {
                                            var profileToSync = wp;
                                            Dispatcher.UIThread.Post(() =>
                                            {
                                                if (requireConfirmPostOffload)
                                                {
                                                    QueueDryRunConfirmation(profileToSync, wpPlan, "POST-OFFLOAD SYNC CONFIRMATION");
                                                    BackgroundNotificationRequested?.Invoke($"Post-offload sync ready for '{profileToSync.Name}' — open Filmrausch to confirm.");
                                                }
                                                else
                                                {
                                                    ShowGlobalStatus($"Post-offload check: syncing new media for '{profileToSync.Name}'...");
                                                    EnqueueMultiFolderSync(profileToSync, wpPlan, followUpPassNumber: 1);
                                                }
                                            });
                                        }
                                    }
                                }
                                if (job.MultiPeerProfile != null && auditRecord.FilesFailed == 0)
                                {
                                    EnqueuePostSyncProxiesAndCloud(job.MultiPeerProfile, auditRecord);
                                }
                                if (job.MultiPeerProfile != null &&
                                         auditRecord.FilesSkippedLocked > 0)
                                {
                                    // One or more files were still being copied/written by Explorer or an NLE.
                                    // Re-arm Watchdog settle check so they sync automatically the moment the copy completes!
                                    var skippedPaths = auditRecord.Files
                                        .Where(f => f.ActionKind == "SkippedLocked" && !string.IsNullOrWhiteSpace(f.SourcePath))
                                        .Select(f => f.SourcePath)
                                        .ToList();
                                    _watchdogManager.ArmRetryCheck(job.MultiPeerProfile.SyncID, skippedPaths, delayMs: 3500);
                                    int skippedCount = auditRecord.FilesSkippedLocked;
                                    string profName = job.MultiPeerProfile.Name;
                                    Dispatcher.UIThread.Post(() =>
                                        ShowGlobalStatus($"Skipped {skippedCount} in-progress file(s) in '{profName}' — will sync automatically once copy finishes."));
                                }
                                else if (job.MultiPeerProfile != null &&
                                         auditRecord.FilesSkippedLocked == 0 &&
                                         job.FollowUpPassNumber < 3)
                                {
                                    // Post-sync verification pass: catch any files added, modified, renamed, or deleted
                                    // while this sync was running (when Watchdog events were suppressed)!
                                    var syncedProfile = job.MultiPeerProfile;
                                    int nextPass = job.FollowUpPassNumber + 1;
                                    var followUpPlan = _multiSyncEngine.BuildSyncPlan(syncedProfile);
                                    if (followUpPlan.CanExecute)
                                    {
                                        bool requireConfirmFollowUp = _stateManager.LoadSettings().RequireSyncConfirmation;
                                        Dispatcher.UIThread.Post(() =>
                                        {
                                            if (requireConfirmFollowUp)
                                            {
                                                QueueDryRunConfirmation(syncedProfile, followUpPlan, "FOLLOW-UP SYNC CONFIRMATION");
                                                BackgroundNotificationRequested?.Invoke($"New changes detected during sync of '{syncedProfile.Name}' — open Filmrausch to confirm.");
                                            }
                                            else
                                            {
                                                ShowGlobalStatus($"New changes detected during sync of '{syncedProfile.Name}' — running follow-up pass ({nextPass}/3)...");
                                                EnqueueMultiFolderSync(syncedProfile, followUpPlan, nextPass);
                                            }
                                        });
                                    }
                                }
                            }
                            else if (job.Status == SyncJobStatus.Failed)
                            {
                                AudioChimeService.PlayErrorChime(chimesOn);
                                Dispatcher.UIThread.Post(() =>
                                    ShowGlobalStatus($"Transfer FAILED: '{job.Name}' — check destination space/integrity."));
                            }
                        }
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        var remainingActive = _pipelineManager.GetActiveJobsSnapshot();
                        if (remainingActive.Length == 0)
                        {
                            CurrentJob = null;
                            CurrentJobOriginText = string.Empty;
                            CurrentJobProgress = 0;
                            CurrentJobSpeed = "0 MB/s";
                            CurrentJobEta = "ETA --";
                            CurrentJobData = "0 B / 0 B";
                            CurrentActionText = "";
                            CurrentActiveFile = "";
                        }
                        else if (ReferenceEquals(CurrentJob, job))
                        {
                            CurrentJob = remainingActive[0];
                            CurrentJobOriginText = remainingActive[0].OriginDisplay;
                        }
                        RefreshPipelineUI();
                        RefreshV12JobsPanel();
                        UpdateVolumeBusyLocks();
                        ReloadTransferHistory();
                    });
        }

        [RelayCommand]
        private async Task CancelSpecificJobAsync(SyncJob? job)
        {
            if (job == null) return;
            if (_activeJobCtsById.TryGetValue(job.Id, out var cts))
            {
                bool verifyEnabled = !string.IsNullOrWhiteSpace(job.VerificationMode) &&
                                     !job.VerificationMode.Contains("None", StringComparison.OrdinalIgnoreCase);
                var timing = job.OffloadRequest?.VerificationTiming ?? OffloadVerificationTiming.AfterEachClip;

                var plan = CancelFlowOptionsBuilder.Build(
                    job.Name,
                    job.OriginTypeBadge == "OFFLOAD" ? "Offload" : "Sync",
                    job.LivePhaseBadge,
                    timing,
                    verifyEnabled,
                    0,
                    0,
                    job.LiveBytesDone,
                    job.LiveTotalBytes,
                    0);

                var choice = await Views.CancelTransferDialog.ShowAsync(plan);
                if (choice == CancelChoiceKind.Continue) return;

                try { cts.Cancel(); } catch { }
                ShowGlobalStatus(choice switch
                {
                    CancelChoiceKind.StopCopyingThenVerify => $"Stopped copying '{job.Name}' — partial files kept as unverified until verified from Reports.",
                    CancelChoiceKind.FinishCurrentFileThenStop => $"Stopping '{job.Name}' cleanly.",
                    CancelChoiceKind.StopVerifyingKeepUnverified => $"Stopped verifying '{job.Name}' — copied files remain listed as unverified.",
                    _ => $"Cancelled '{job.Name}'."
                });
            }
            else
            {
                bool ok = await Views.ConfirmActionDialog.ShowAsync(
                    $"Remove queued job \"{job.Name}\"?",
                    $"Remove \"{job.Name}\" from the transfer queue?",
                    "Remove Job");
                if (!ok) return;

                _pipelineManager.Cancel(job.Id);
                RefreshPipelineUI();
                RefreshV12JobsPanel();
            }
        }

        [RelayCommand]
        private async Task UndoAbortedSyncAsync()
        {
            var journal = _pendingAbortedSyncJournal;
            if (journal == null || IsUndoingAbortedSync) return;

            IsUndoingAbortedSync = true;
            _watchdogManager.SetSyncSuppression(journal.ProfileId, true);
            ShowGlobalStatus($"Undoing aborted sync '{journal.ProfileName}' & restoring staged files...");

            try
            {
                var (reverted, errors) = await Task.Run(journal.UndoAll);
                _pendingAbortedSyncJournal = null;
                HasAbortedSyncUndoPrompt = false;
                foreach (var p in _allSyncProfiles) p.RefreshComputedStatuses();
                ShowGlobalStatus(errors == 0
                    ? $"Aborted sync '{journal.ProfileName}' undone — restored/reverted {reverted} item(s)."
                    : $"Aborted sync '{journal.ProfileName}' partially undone ({reverted} reverted, {errors} error(s)).");
            }
            finally
            {
                _watchdogManager.SetSyncSuppression(journal.ProfileId, false);
                IsUndoingAbortedSync = false;
            }
        }

        [RelayCommand]
        private async Task KeepAbortedSyncChangesAsync()
        {
            var journal = _pendingAbortedSyncJournal;
            if (journal == null || IsUndoingAbortedSync) return;

            _pendingAbortedSyncJournal = null;
            HasAbortedSyncUndoPrompt = false;
            await Task.Run(journal.CleanupStaging);
            foreach (var p in _allSyncProfiles) p.RefreshComputedStatuses();
            ShowGlobalStatus($"Kept partial changes from '{journal.ProfileName}' and cleaned up temporary backup files.");
        }

        [RelayCommand]
        private void TogglePipeline() => IsPipelineVisible = !IsPipelineVisible;

        private void RefreshPipelineUI()
        {
            var snapshot = _pipelineManager.GetQueueSnapshot();
            PipelineQueue.Clear();
            foreach (var job in snapshot) PipelineQueue.Add(job);
            IsPipelineQueueEmpty = PipelineQueue.Count == 0;
            CurrentJob = _pipelineManager.CurrentJob;

            if (CurrentJob == null && PipelineQueue.Count == 0)
            {
                HasActiveTransfer = false;
                IsPipelineVisible = false;
            }
            NotifyWorkLockStateChanged();
        }

        public void ResetProfileBuilderForm()
        {
            var settings = _stateManager.LoadSettings();
            _editingProfileId = null;
            ProfileBuilderTitle = "NEW MULTI-FOLDER SYNC PROFILE";
            ProfileBuilderSaveText = "Save Sync Profile";
            ClearBuilderValidation();

            ProfileName = "New Multi-Folder Sync";
            SelectedEditorScopeOption = ProfileScopeFilter == "Global" ? EditorScopeOptions[1] : EditorScopeOptions[0];
            EditorPeerPaths.Clear();
            SelectedVerificationMode = MatchVerificationOption(settings.DefaultHashAlgo);
            EditorIncludeHeavyMedia = true;
            EditorIncludeProxies = true;
            EditorIncludeOtherFiles = true;
            SelectedProfileExcludeModeOption = ProfileExcludeModeOptions[0];
            CustomIgnorePatterns = string.Empty;
        }

        private void SetBuilderValidation(string error)
        {
            ProfileValidationError = error;
            HasProfileValidationError = !string.IsNullOrWhiteSpace(error);
        }

        private void ClearBuilderValidation()
        {
            ProfileValidationError = string.Empty;
            HasProfileValidationError = false;
        }

        [RelayCommand]
        private void DismissGlobalStatus()
        {
            HasGlobalStatusMessage = false;
            GlobalStatusMessage = string.Empty;
        }

        private void ShowGlobalStatus(string message)
        {
            GlobalStatusMessage = message;
            HasGlobalStatusMessage = !string.IsNullOrWhiteSpace(message);
        }

        private void ShowProfilesBanner(string message) => ShowGlobalStatus(message);

        private void ShowHardwareBanner(string message) => ShowGlobalStatus(message);

        // --- REPORTS & HISTORY LOGIC ---

        partial void OnSelectedReportDayFilterChanged(string value) => ApplyTransferHistoryFilter();
        partial void OnSelectedReportChangeFilterChanged(string value) => ApplyTransferHistoryFilter();
        partial void OnReportFilterCopiedChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportFilterUpdatedChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportFilterMovedChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportFilterDeletedChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportFilterVerifiedChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportFilterSkippedLockedChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportFilterErrorsChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportFilterNoChangesChanged(bool value) { if (!_suppressReportActionFilterRefresh) ApplyTransferHistoryFilter(); }
        partial void OnReportIncludeGlobalRunsChanged(bool value) => ReloadTransferHistory();
        partial void OnSelectedHistoryRecordChanged(TransferRecord? value) => HasSelectedHistoryRecord = value != null;

        [RelayCommand]
        private void SelectAllReportActionFilters()
        {
            _suppressReportActionFilterRefresh = true;
            try
            {
                ReportFilterCopied = true;
                ReportFilterUpdated = true;
                ReportFilterMoved = true;
                ReportFilterDeleted = true;
                ReportFilterVerified = true;
                ReportFilterSkippedLocked = true;
                ReportFilterErrors = true;
                ReportFilterNoChanges = true;
            }
            finally
            {
                _suppressReportActionFilterRefresh = false;
            }
            ApplyTransferHistoryFilter();
        }

        [RelayCommand]
        private void ClearReportActionFilters()
        {
            _suppressReportActionFilterRefresh = true;
            try
            {
                ReportFilterCopied = false;
                ReportFilterUpdated = false;
                ReportFilterMoved = false;
                ReportFilterDeleted = false;
                ReportFilterVerified = false;
                ReportFilterSkippedLocked = false;
                ReportFilterErrors = false;
                ReportFilterNoChanges = false;
            }
            finally
            {
                _suppressReportActionFilterRefresh = false;
            }
            ApplyTransferHistoryFilter();
        }

        private bool MatchesSelectedActionFilters(TransferRecord rec)
        {
            if (ReportFilterCopied && ReportFilterUpdated && ReportFilterMoved && ReportFilterDeleted &&
                ReportFilterVerified && ReportFilterSkippedLocked && ReportFilterErrors && ReportFilterNoChanges)
            {
                return true;
            }

            if (!ReportFilterCopied && !ReportFilterUpdated && !ReportFilterMoved && !ReportFilterDeleted &&
                !ReportFilterVerified && !ReportFilterSkippedLocked && !ReportFilterErrors && !ReportFilterNoChanges)
            {
                return false;
            }

            bool hasCopied = rec.FilesCopied > 0 ||
                rec.Files.Any(f => string.Equals(f.ActionKind, "Copied", StringComparison.OrdinalIgnoreCase));
            bool hasUpdated = rec.FilesUpdated > 0 ||
                rec.Files.Any(f => string.Equals(f.ActionKind, "Updated", StringComparison.OrdinalIgnoreCase));
            bool hasMoved = rec.FilesMoved > 0 ||
                rec.Files.Any(f => string.Equals(f.ActionKind, "Moved", StringComparison.OrdinalIgnoreCase));
            bool hasDeleted = rec.FilesDeleted > 0 ||
                rec.Files.Any(f => string.Equals(f.ActionKind, "Deleted", StringComparison.OrdinalIgnoreCase));
            bool hasVerified =
                string.Equals(rec.JobType, "ASC-MHL Verify", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rec.JobType, "Peer Verify & Seal", StringComparison.OrdinalIgnoreCase) ||
                rec.Files.Any(f => string.Equals(f.ActionKind, "Verified", StringComparison.OrdinalIgnoreCase));
            bool hasSkippedLocked = rec.FilesSkippedLocked > 0 ||
                rec.Files.Any(f => string.Equals(f.ActionKind, "SkippedLocked", StringComparison.OrdinalIgnoreCase));
            bool hasErrors = rec.FilesFailed > 0 ||
                string.Equals(rec.Status, "Failed", StringComparison.OrdinalIgnoreCase) ||
                rec.Files.Any(f =>
                    string.Equals(f.ActionKind, "Failed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(f.ActionKind, "Mismatch", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(f.ActionKind, "Missing", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(f.ActionKind, "Error", StringComparison.OrdinalIgnoreCase));
            bool isNoChanges = !hasCopied && !hasUpdated && !hasMoved && !hasDeleted &&
                               !hasVerified && !hasSkippedLocked && !hasErrors;

            return (ReportFilterCopied && hasCopied) ||
                   (ReportFilterUpdated && hasUpdated) ||
                   (ReportFilterMoved && hasMoved) ||
                   (ReportFilterDeleted && hasDeleted) ||
                   (ReportFilterVerified && hasVerified) ||
                   (ReportFilterSkippedLocked && hasSkippedLocked) ||
                   (ReportFilterErrors && hasErrors) ||
                   (ReportFilterNoChanges && isNoChanges);
        }

        [RelayCommand]
        private void SetReportsTabMode(string mode)
        {
            IsReportsArchiveMode = string.Equals(mode, "Archive", StringComparison.OrdinalIgnoreCase);
            IsReportsActiveDayMode = !IsReportsArchiveMode;
            ReportsBulkArchiveButtonText = IsReportsArchiveMode ? "Restore Selected" : "Archive Selected";
            ReportsCardArchiveButtonText = IsReportsArchiveMode ? "Restore" : "Archive";
            ApplyTransferHistoryFilter();
        }

        private bool IsFromActiveShootDay(TransferRecord rec)
        {
            int activeDayNum = ActiveProject?.ShootDayNumber ?? 1;
            string activeDateIso = ActiveProject?.ActiveShootDayDateIso ?? DateTime.Now.ToString("yyyy-MM-dd");

            if (string.IsNullOrEmpty(rec.ProjectId))
            {
                return string.Equals(rec.ShootDayDateIso, activeDateIso, StringComparison.OrdinalIgnoreCase);
            }

            return rec.ShootDayNumber == activeDayNum &&
                   string.Equals(rec.ShootDayDateIso, activeDateIso, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsRecordArchived(TransferRecord rec)
        {
            // Manual move always wins
            if (rec.ManualArchiveOverride.HasValue)
                return rec.ManualArchiveOverride.Value;

            // Night-shoot safe: auto-archive ONLY if from a previous day/date AND already summarized in a PDF!
            return !IsFromActiveShootDay(rec) && rec.IsExportedInSummary;
        }

        private bool IsRecordInActiveDay(TransferRecord rec) => !IsRecordArchived(rec);

        [RelayCommand]
        private void ReloadTransferHistory() => _ = ReloadTransferHistoryAsync(forceDiskRead: true);

        private async Task ReloadTransferHistoryAsync(bool forceDiskRead)
        {
            if (forceDiskRead || !_hasLoadedTransferHistoryOnce)
            {
                var loaded = await Task.Run(() => _stateManager.LoadTransferRecords(projectId: null));
                Dispatcher.UIThread.Post(() =>
                {
                    _rawDiskTransferRecords.Clear();
                    _rawDiskTransferRecords.AddRange(loaded);
                    _hasLoadedTransferHistoryOnce = true;
                    RebuildTransferHistoryFromMemory();
                });
            }
            else
            {
                RebuildTransferHistoryFromMemory();
            }
        }

        private void RebuildTransferHistoryFromMemory()
        {
            string? activeId = IsNoProject(ActiveProject) ? null : ActiveProject?.ProjectId;

            _allTransferRecords.Clear();
            foreach (var rec in _rawDiskTransferRecords)
            {
                bool matchesActive = !string.IsNullOrEmpty(activeId) &&
                                     string.Equals(rec.ProjectId, activeId, StringComparison.OrdinalIgnoreCase);
                bool isGlobal = string.IsNullOrEmpty(rec.ProjectId);

                if (matchesActive || (ReportIncludeGlobalRuns && isGlobal))
                {
                    _allTransferRecords.Add(rec);
                }
            }

            int activeCount = _allTransferRecords.Count(r => !IsRecordArchived(r));
            int archiveCount = _allTransferRecords.Count - activeCount;
            ReportsActiveDayTabLabel = $"Active ({activeCount})";
            ReportsArchiveTabLabel = $"Archive ({archiveCount})";

            string prevFilter = SelectedReportDayFilter;
            var archivedDayKeys = _allTransferRecords
                .Where(IsRecordArchived)
                .Select(r => r.ShootDayFilterKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            ReportDayFilterOptions.Clear();
            ReportDayFilterOptions.Add("All Archived Days");
            foreach (var dk in archivedDayKeys) ReportDayFilterOptions.Add(dk);

            SelectedReportDayFilter = ReportDayFilterOptions.Contains(prevFilter)
                ? prevFilter
                : "All Archived Days";

            ApplyTransferHistoryFilter();
        }

        private void ApplyTransferHistoryFilter()
        {
            TransferHistory.Clear();

            IEnumerable<TransferRecord> query = IsReportsArchiveMode
                ? _allTransferRecords.Where(IsRecordArchived)
                : _allTransferRecords.Where(r => !IsRecordArchived(r));

            if (IsReportsArchiveMode &&
                !string.IsNullOrWhiteSpace(SelectedReportDayFilter) &&
                SelectedReportDayFilter != "All Archived Days")
            {
                query = query.Where(r => string.Equals(r.ShootDayFilterKey, SelectedReportDayFilter, StringComparison.OrdinalIgnoreCase));
            }

            if (SelectedReportChangeFilter == "With Changes Only")
            {
                query = query.Where(r => r.HasFileChanges);
            }
            else if (SelectedReportChangeFilter == "No-Change Checks Only")
            {
                query = query.Where(r => !r.HasFileChanges);
            }

            query = query.Where(MatchesSelectedActionFilters);

            foreach (var rec in query)
            {
                TransferHistory.Add(rec);
            }

            HasNoTransferHistory = TransferHistory.Count == 0;
            ReportsEmptyTitle = IsReportsArchiveMode
                ? "Archive Is Empty"
                : $"No Active Transfers for {ActiveProject?.ShootDayWithDateDisplay ?? "Today"}";
            ReportsEmptySubtitle = IsReportsArchiveMode
                ? "Transfers move to Archive automatically once they are from a previous day AND exported in a Daily PDF — or when you manually click Archive."
                : "Unreported transfers from night shoots stay right here until summarized in a Daily PDF (or manually archived).";

            long totalBytes = TransferHistory.Sum(r => r.TotalBytesTransferred);
            int totalFiles = TransferHistory.Sum(r => r.FilesCopied + r.FilesUpdated);
            ReportsSummaryStats = $"{TransferHistory.Count} transfer(s) • {totalFiles} file(s) verified • {TransferFileRecord.FormatBytes(totalBytes)}";

            if (SelectedHistoryRecord != null && !TransferHistory.Contains(SelectedHistoryRecord))
            {
                SelectedHistoryRecord = TransferHistory.FirstOrDefault();
            }
            else if (SelectedHistoryRecord == null && TransferHistory.Count > 0)
            {
                SelectedHistoryRecord = TransferHistory[0];
            }
        }

        [RelayCommand]
        private void SelectAllReportRuns()
        {
            foreach (var r in TransferHistory) r.IsSelected = true;
        }

        [RelayCommand]
        private void SelectNoneReportRuns()
        {
            foreach (var r in TransferHistory) r.IsSelected = false;
        }

        [RelayCommand]
        private void InspectHistoryRecord(TransferRecord? record)
        {
            SelectedHistoryRecord = record;
        }

        [RelayCommand]
        private void ToggleArchiveRecord(TransferRecord? record)
        {
            if (record == null) return;
            bool moveToArchive = !IsRecordArchived(record);
            record.ManualArchiveOverride = moveToArchive;

            // Instant in-memory UI update (0 ms lag), persist JSON asynchronously off the UI thread!
            RebuildTransferHistoryFromMemory();
            _ = Task.Run(() => _stateManager.SaveTransferRecord(record));

            ShowReportsBanner(moveToArchive
                ? $"Moved '{record.JobName}' to Archive."
                : $"Restored '{record.JobName}' to Active transfers.");
        }

        [RelayCommand]
        private void BulkMoveSelectedArchive()
        {
            var selected = TransferHistory.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0)
            {
                ShowReportsBanner("Select at least one transfer first.");
                return;
            }

            bool moveToArchive = !IsReportsArchiveMode;
            foreach (var rec in selected)
            {
                rec.ManualArchiveOverride = moveToArchive;
            }

            // Instant in-memory UI update (0 ms lag), persist JSON files asynchronously off the UI thread!
            RebuildTransferHistoryFromMemory();
            _ = Task.Run(() =>
            {
                foreach (var rec in selected)
                {
                    _stateManager.SaveTransferRecord(rec);
                }
            });

            ShowReportsBanner(moveToArchive
                ? $"Archived {selected.Count} selected transfer(s)."
                : $"Restored {selected.Count} selected transfer(s) to Active.");
        }

        [RelayCommand]
        private async Task DeleteHistoryRecordAsync(TransferRecord? record)
        {
            if (record == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                "Delete transfer history record?",
                $"Permanently delete the history log entry for \"{record.JobName}\"?\n\nCopied footage on your drives will not be affected.",
                "Delete Record");
            if (!ok) return;

            string recordId = record.RecordId;
            string jobName = record.JobName;

            // Instant in-memory removal (0 ms lag) — delete JSON file asynchronously off the UI thread!
            _rawDiskTransferRecords.RemoveAll(r => string.Equals(r.RecordId, recordId, StringComparison.OrdinalIgnoreCase));
            _allTransferRecords.RemoveAll(r => string.Equals(r.RecordId, recordId, StringComparison.OrdinalIgnoreCase));
            TransferHistory.Remove(record);
            if (SelectedHistoryRecord == record)
            {
                SelectedHistoryRecord = TransferHistory.FirstOrDefault();
            }

            RebuildTransferHistoryFromMemory();
            _ = Task.Run(() => _stateManager.DeleteTransferRecord(recordId));
            ShowReportsBanner($"Removed transfer log '{jobName}' from history.");
        }

        [RelayCommand]
        private void DismissReportsBanner()
        {
            HasReportsStatusMessage = false;
            ReportsStatusMessage = string.Empty;
        }

        private void ShowReportsBanner(string message) => ShowGlobalStatus(message);

        public string BuildDefaultReportBaseName()
        {
            var selected = TransferHistory.Where(r => r.IsSelected).ToList();
            string proj = string.IsNullOrWhiteSpace(ActiveProject?.Name) ? "Filmrausch" : ActiveProject.Name;
            string safeProj = new string(proj.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Replace(' ', '_');

            string day;
            if (IsReportsArchiveMode && selected.Count > 0)
            {
                var first = selected[0];
                day = first.ShootDayNumber > 0
                    ? $"Day{first.ShootDayNumber:D2}_{first.ShootDayDateIso}"
                    : $"Archive_{first.ShootDayDateIso}";
            }
            else
            {
                day = ActiveProject != null
                    ? $"Day{ActiveProject.ShootDayNumber:D2}_{ActiveProject.ActiveShootDayDateIso}"
                    : DateTime.Now.ToString("yyyy-MM-dd");
            }
            return $"{safeProj}_{day}_DIT_Report";
        }

        public async Task ExportDailyPdfToPathAsync(string outputPdfPath)
        {
            var selected = TransferHistory.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0)
            {
                ShowReportsBanner("Select at least one transfer run to include in the PDF report.");
                return;
            }

            IsExportingReport = true;
            ShowReportsBanner(ReportIncludeFourFrameStrips
                ? $"Generating Daily PDF Report with 4-frame contact strips ({selected.Count} run(s))..."
                : $"Generating Daily PDF Report ({selected.Count} run(s))...");

            try
            {
                var proj = ActiveProject;
                bool useRecordDay = IsReportsArchiveMode && selected.Count > 0;
                var distinctDays = selected.Select(s => s.ShootDayLabel).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var distinctDates = selected.Select(s => s.DateDisplay).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                string shootDayText = useRecordDay
                    ? (distinctDays.Count == 1 ? distinctDays[0] : "Archive")
                    : (proj?.ShootDayDisplay ?? selected[0].ShootDayLabel);

                string shootDateText = useRecordDay
                    ? (distinctDates.Count == 1 ? distinctDates[0] : $"{distinctDates.Last()} – {distinctDates.First()}")
                    : (proj?.ActiveShootDayDateDisplay ?? selected[0].DateDisplay);

                var opts = new DailyReportOptions
                {
                    ProjectName = proj?.Name ?? selected[0].ProjectName,
                    ShootDayDisplay = shootDayText,
                    ShootDateDisplay = shootDateText,
                    ProductionCompany = proj?.ProductionCompany ?? selected[0].ProductionCompany,
                    Client = proj?.Client ?? selected[0].Client,
                    Director = proj?.Director ?? selected[0].Director,
                    Cinematographer = proj?.Cinematographer ?? selected[0].Cinematographer,
                    DitOperator = !string.IsNullOrWhiteSpace(proj?.DitOperator) ? proj.DitOperator : OperatorName,
                    CustomLogoPath = proj?.CustomLogoPath ?? selected[0].CustomLogoPath,
                    IncludeFileDetails = ReportIncludeFileDetails,
                    IncludeFourFrameStrips = ReportIncludeFourFrameStrips,
                    StripFrameCount = Math.Clamp((int)Math.Round(ReportStripFrameCount ?? 4m), 1, 12),
                    DensityMode = ReportUseCompactTablePdf ? ReportDensityMode.CompactTable : ReportDensityMode.CompactWithStrips
                };

                string writtenPath = await Task.Run(() => _reportExporter.ExportDailyPdf(selected, opts, outputPdfPath));

                // Mark all included transfers as summarized in a PDF so previous-day runs can safely auto-archive!
                DateTime nowUtc = DateTime.UtcNow;
                foreach (var rec in selected)
                {
                    rec.IsExportedInSummary = true;
                    rec.ExportedUtc = nowUtc;
                    // Clear any manual "keep in active" pin only if it was never manually pinned, leaving manual overrides intact
                    _stateManager.SaveTransferRecord(rec);
                }
                ReloadTransferHistory();

                ShowReportsBanner($"Exported Daily PDF Report ({selected.Count} run(s) marked as summarized): {Path.GetFileName(writtenPath)}");
                OpenFileWithDefaultApp(writtenPath);

                if (ActiveProject?.PlatformLink?.IsPaired == true && ActiveProject.PlatformLink.AutoUploadDailyReports)
                {
                    _ = TryUploadExportedPdfToPlatformAsync(selected, writtenPath, explicitUserAction: false);
                }
            }
            catch (Exception ex)
            {
                ShowReportsBanner($"PDF export failed: {ex.Message}");
            }
            finally
            {
                IsExportingReport = false;
            }
        }

        public async Task ExportCsvToPathAsync(string outputCsvPath)
        {
            var selected = TransferHistory.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0)
            {
                ShowReportsBanner("Select at least one transfer run to include in the CSV export.");
                return;
            }

            IsExportingReport = true;
            try
            {
                string writtenPath = await Task.Run(() => _reportExporter.ExportCsv(selected, outputCsvPath));
                ShowReportsBanner($"Exported CSV Transfer Ledger: {Path.GetFileName(writtenPath)}");
                OpenFolderInExplorer(Path.GetDirectoryName(writtenPath));
            }
            catch (Exception ex)
            {
                ShowReportsBanner($"CSV export failed: {ex.Message}");
            }
            finally
            {
                IsExportingReport = false;
            }
        }

        private static void OpenFileWithDefaultApp(string filePath)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = filePath,
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch { }
        }

        private string MatchVerificationOption(string? saved)
        {
            if (string.IsNullOrWhiteSpace(saved)) return VerificationModes[0];
            var exact = VerificationModes.FirstOrDefault(m => string.Equals(m, saved, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            if (saved.Contains("xxHash3-128", StringComparison.OrdinalIgnoreCase) || saved.Contains("xxh128", StringComparison.OrdinalIgnoreCase)) return VerificationModes[1];
            if (saved.Contains("xxHash3", StringComparison.OrdinalIgnoreCase) || saved.Contains("xxh3", StringComparison.OrdinalIgnoreCase)) return VerificationModes[0];
            if (saved.Contains("xxHash", StringComparison.OrdinalIgnoreCase) || saved.Contains("xxh64", StringComparison.OrdinalIgnoreCase)) return VerificationModes[2];
            if (saved.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) || saved.Contains("SHA256", StringComparison.OrdinalIgnoreCase)) return VerificationModes[3];
            if (saved.Contains("SHA1", StringComparison.OrdinalIgnoreCase) || saved.Contains("SHA-1", StringComparison.OrdinalIgnoreCase)) return VerificationModes[4];
            if (saved.Contains("MD5", StringComparison.OrdinalIgnoreCase)) return VerificationModes[5];
            return VerificationModes[6];
        }

        // --- OFFLOAD MEDIA (1 -> N SIMULTANEOUS INGEST) LOGIC ---

        partial void OnOffloadCameraLabelChanged(string value)
        {
            ApplyRememberedCameraDefaults(value);
            UpdateOffloadPreview();
        }
        partial void OnOffloadRollLabelChanged(string value) => UpdateOffloadPreview();
        partial void OnOffloadCustomNameChanged(string value) => UpdateOffloadPreview();
        partial void OnOffloadFolderTemplateChanged(string value) => UpdateOffloadPreview();
        partial void OnSelectedOffloadPresetChanged(OffloadPreset? value)
        {
            if (value != null) ApplyOffloadPreset(value);
        }

        [RelayCommand]
        private void ToggleOffloadSettingsDrawer() => IsOffloadSettingsDrawerOpen = !IsOffloadSettingsDrawerOpen;

        public void AddProjectOffloadDestination(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            try
            {
                string full = Path.GetFullPath(rawPath.Trim());
                if (File.Exists(full)) full = Path.GetDirectoryName(full) ?? full;
                string? root = Path.GetPathRoot(full);
                if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                    full = Path.TrimEndingDirectorySeparator(full);

                if (!EditProjectOffloadDestinations.Any(d => string.Equals(d, full, StringComparison.OrdinalIgnoreCase)))
                {
                    EditProjectOffloadDestinations.Add(full);
                }
            }
            catch { }
        }

        [RelayCommand]
        private async Task RemoveProjectOffloadDestinationAsync(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                "Remove backup target?",
                $"Remove '{path}' from this project's backup targets?\n\nExisting files on the drive will not be deleted.",
                "Remove");
            if (!ok) return;

            var match = EditProjectOffloadDestinations.FirstOrDefault(d => string.Equals(d, path, StringComparison.OrdinalIgnoreCase));
            if (match != null) EditProjectOffloadDestinations.Remove(match);
        }

        [RelayCommand]
        private async Task RestoreFakeFormattedCardAsync(VolumeEntity? volume)
        {
            if (volume == null) return;
            string letter = volume.LastKnownLetter;
            var res = await Task.Run(() => RunRestoreFakeFormatWithAutoElevation(letter));
            ShowGlobalStatus(res.Message);
            await Task.Delay(300);
            RefreshHardwareStatus();
        }

        private void LoadProjectOffloadConfiguration(DitProject project)
        {
            var activeVols = ActiveVolumes.ToList();
            OffloadDestinationRoots.Clear();
            foreach (var root in project.OffloadDestinationRoots)
            {
                project.OffloadDestinationVolumeSerials.TryGetValue(root, out string? serial);
                string resolved = VolumeManager.RemapPathRoot(root, serial, activeVols);
                if (!OffloadDestinationRoots.Any(d => string.Equals(d, resolved, StringComparison.OrdinalIgnoreCase)))
                {
                    OffloadDestinationRoots.Add(resolved);
                }
            }

            OffloadVerificationMode = MatchVerificationOption(project.OffloadVerificationMode);
            OffloadSkipExistingVerified = project.OffloadSkipExistingVerified;
            OffloadDoubleVerifySource = project.OffloadDoubleVerifySource;
            OffloadAutoEjectSource = project.OffloadAutoEjectSource;
            OffloadFakeFormatBeforeEject = project.OffloadFakeFormatBeforeEject;
            OffloadRequireTwoTargetsForFakeFormat = project.OffloadRequireTwoTargetsForFakeFormat;
            OffloadAllowSubfolderFakeFormat = project.OffloadAllowSubfolderFakeFormat;

            // Load project-level Auto-Proxy defaults
            LoadOffloadAutoProxyFromProject(project);

            OffloadKnownCameraNames.Clear();
            foreach (var mem in project.CameraMemories.OrderByDescending(m => m.LastUsedUtc))
            {
                if (!string.IsNullOrWhiteSpace(mem.CameraName) && !OffloadKnownCameraNames.Contains(mem.CameraName))
                    OffloadKnownCameraNames.Add(mem.CameraName);
            }

            var latestCam = project.CameraMemories.OrderByDescending(m => m.LastUsedUtc).FirstOrDefault();
            if (latestCam != null)
            {
                OffloadCameraLabel = latestCam.CameraName;
                OffloadCameraModel = latestCam.CameraModel;
                if (!string.IsNullOrWhiteSpace(latestCam.LastRollLabel))
                    OffloadRollLabel = latestCam.ComputeNextRoll();
            }

            // Project-level Folder Structure Template & Rename Rules are the single source of truth
            // (with seamless fallback to legacy per-camera memory if not yet migrated).
            if (!string.IsNullOrWhiteSpace(project.OffloadFolderTemplate))
            {
                OffloadFolderTemplate = project.OffloadFolderTemplate;
            }
            else if (latestCam != null && !string.IsNullOrWhiteSpace(latestCam.FolderTokenTemplate))
            {
                OffloadFolderTemplate = latestCam.FolderTokenTemplate;
            }

            OffloadRenameRules.Clear();
            var rulesSource = project.OffloadRenameRules.Count > 0
                ? project.OffloadRenameRules
                : (latestCam?.RenameRules ?? new List<RegexRenameRule>());
            foreach (var r in rulesSource) OffloadRenameRules.Add(r);
            OnPropertyChanged(nameof(OffloadRenameRulesBadgeText));

            _ = RunOffloadPreFlightAsync();
        }

        public string OffloadRenameRulesBadgeText => OffloadRenameRules.Count switch
        {
            0 => "Rename: Off",
            1 => "1 Rename Rule",
            _ => $"{OffloadRenameRules.Count} Rename Rules"
        };

        private void SaveOffloadAutoProxyToProject(DitProject project)
        {
            project.OffloadAutoGenerateProxies = OffloadAutoGenerateProxies;
            project.OffloadAutoProxyTargetMode = IsOffloadProxyCustomLocationMode
                ? OffloadProxyTargetMode.CustomLocation
                : (IsOffloadProxySelectedBackupsMode ? OffloadProxyTargetMode.SelectedBackups : OffloadProxyTargetMode.AllBackups);
            project.OffloadAutoProxySelectedRoots = OffloadProxyTargetChoices
                .Where(c => c.IsSelected)
                .Select(c => c.RootPath)
                .ToList();
            project.OffloadAutoProxyCustomLocationRoot = OffloadAutoProxyAdditionalLocations.FirstOrDefault() ?? OffloadAutoProxyCustomLocationRoot?.Trim() ?? string.Empty;
            project.OffloadAutoProxyAdditionalLocations = OffloadAutoProxyAdditionalLocations
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            project.OffloadAutoProxyIncludeProxySubfolder = OffloadAutoProxyIncludeSubfolder;
            project.OffloadAutoProxyCodecPreset = OptionToCodec(SelectedOffloadProxyCodecOption);
            project.OffloadAutoProxyResolution = OptionToResolution(SelectedOffloadProxyResolutionOption);
            project.OffloadAutoProxyBitrateMbps = Math.Clamp(OffloadAutoProxyBitrateMbps, 1, 100);
            project.OffloadAutoProxyLutPath = OffloadAutoProxyLutPath?.Trim() ?? string.Empty;
            project.OffloadAutoProxyUseGpu = OffloadAutoProxyUseGpu;
            project.OffloadAutoProxyBurnInTimecode = OffloadAutoProxyBurnInTimecode;
            project.OffloadAutoProxyBurnInClipName = OffloadAutoProxyBurnInClipName;
            var selectedCloudIds = OffloadAutoProxyCloudTargetChoices
                .Where(c => c.IsSelected)
                .Select(c => c.RootPath)
                .ToList();
            project.OffloadAutoProxyQueueToCloud = OffloadAutoProxyQueueToCloud && selectedCloudIds.Count > 0;
            project.OffloadAutoProxyCloudTargetIds = selectedCloudIds;
        }

        private void LoadOffloadAutoProxyFromProject(DitProject project)
        {
            OffloadAutoGenerateProxies = project.OffloadAutoGenerateProxies;
            SelectedOffloadProxyTargetModeOption = project.OffloadAutoProxyTargetMode switch
            {
                OffloadProxyTargetMode.SelectedBackups => OffloadProxyTargetModeOptions[1],
                OffloadProxyTargetMode.CustomLocation => OffloadProxyTargetModeOptions[2],
                _ => OffloadProxyTargetModeOptions[0]
            };
            OffloadAutoProxyCustomLocationRoot = project.OffloadAutoProxyCustomLocationRoot ?? string.Empty;
            OffloadAutoProxyAdditionalLocations.Clear();
            if (project.OffloadAutoProxyAdditionalLocations != null)
            {
                foreach (var loc in project.OffloadAutoProxyAdditionalLocations)
                    if (!string.IsNullOrWhiteSpace(loc)) OffloadAutoProxyAdditionalLocations.Add(loc);
            }
            if (!string.IsNullOrWhiteSpace(project.OffloadAutoProxyCustomLocationRoot) &&
                !OffloadAutoProxyAdditionalLocations.Any(p => string.Equals(p, project.OffloadAutoProxyCustomLocationRoot, StringComparison.OrdinalIgnoreCase)))
            {
                OffloadAutoProxyAdditionalLocations.Add(project.OffloadAutoProxyCustomLocationRoot);
            }
            OffloadAutoProxyIncludeSubfolder = project.OffloadAutoProxyIncludeProxySubfolder;
            SelectedOffloadProxyCodecOption = CodecToOption(project.OffloadAutoProxyCodecPreset);
            SelectedOffloadProxyResolutionOption = ResolutionToOption(project.OffloadAutoProxyResolution);
            OffloadAutoProxyBitrateMbps = Math.Clamp(project.OffloadAutoProxyBitrateMbps, 1, 100);
            OffloadAutoProxyLutPath = project.OffloadAutoProxyLutPath ?? string.Empty;
            OffloadAutoProxyUseGpu = project.OffloadAutoProxyUseGpu;
            OffloadAutoProxyBurnInTimecode = project.OffloadAutoProxyBurnInTimecode;
            OffloadAutoProxyBurnInClipName = project.OffloadAutoProxyBurnInClipName;
            SyncOffloadAutoProxyCloudTargetChoices(project.OffloadAutoProxyCloudTargetIds);
            OffloadAutoProxyQueueToCloud = project.OffloadAutoProxyQueueToCloud && HasAvailableProjectCloudTargets;

            SyncOffloadProxyTargetChoices();
            if (project.OffloadAutoProxySelectedRoots.Count > 0)
            {
                foreach (var choice in OffloadProxyTargetChoices)
                {
                    choice.IsSelected = project.OffloadAutoProxySelectedRoots.Any(r =>
                        string.Equals(r, choice.RootPath, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        private bool _suppressCameraLookup;
        private void ApplyRememberedCameraDefaults(string? cameraName)
        {
            if (_suppressCameraLookup || ActiveProject == null || string.IsNullOrWhiteSpace(cameraName)) return;
            var mem = ActiveProject.CameraMemories.FirstOrDefault(m =>
                string.Equals(m.CameraName, cameraName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (mem == null)
            {
                // Spec C2: Typing a NEW camera name automatically starts at roll 001!
                OffloadRollLabel = "001";
                return;
            }

            if (string.IsNullOrWhiteSpace(ActiveProject.OffloadFolderTemplate) && !string.IsNullOrWhiteSpace(mem.FolderTokenTemplate))
                OffloadFolderTemplate = mem.FolderTokenTemplate;
            OffloadRollLabel = mem.ComputeNextRoll();
            if (!string.IsNullOrWhiteSpace(mem.CameraModel))
                OffloadCameraModel = mem.CameraModel;

            if (ActiveProject.OffloadRenameRules.Count == 0 && mem.RenameRules.Count > 0)
            {
                OffloadRenameRules.Clear();
                foreach (var r in mem.RenameRules) OffloadRenameRules.Add(r);
                OnPropertyChanged(nameof(OffloadRenameRulesBadgeText));
            }
        }

        private void RecordCameraOffloadMemory(OffloadRequest req)
        {
            // Look up the originating project by ProjectId (so even if the user switched projects mid-job,
            // the camera & roll are always saved to the right project — Bug A1!)
            var targetProject = !string.IsNullOrWhiteSpace(req.ProjectId)
                ? Projects.FirstOrDefault(p => string.Equals(p.ProjectId, req.ProjectId, StringComparison.OrdinalIgnoreCase)) ?? ActiveProject
                : ActiveProject;
            if (targetProject == null || IsNoProject(targetProject)) return;

            string camName = string.IsNullOrWhiteSpace(req.CameraLabel) ? "CamA" : req.CameraLabel.Trim();
            var mem = targetProject.CameraMemories.FirstOrDefault(m =>
                string.Equals(m.CameraName, camName, StringComparison.OrdinalIgnoreCase));
            if (mem == null)
            {
                mem = new ProjectCameraMemory { CameraName = camName };
                targetProject.CameraMemories.Add(mem);
            }

            mem.CameraModel = req.CameraModel;
            mem.FolderTokenTemplate = req.FolderTokenTemplate;
            mem.LastRollLabel = string.IsNullOrWhiteSpace(req.RollLabel) ? "001" : req.RollLabel.Trim();
            mem.UsesLastCompletedRollSemantics = true;
            var trailingDigits = new string(mem.LastRollLabel.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
            if (trailingDigits.Length > 0) mem.RollDigits = Math.Clamp(trailingDigits.Length, 1, 6);
            mem.LastUsedUtc = DateTime.UtcNow;
            mem.RenameRules = req.RenameRules.ToList();
            if (!string.IsNullOrWhiteSpace(req.SourceVolumeSerial) &&
                req.SourceVolumeSerial != "UNKNOWN" &&
                !mem.KnownCardSerials.Contains(req.SourceVolumeSerial, StringComparer.OrdinalIgnoreCase))
            {
                mem.KnownCardSerials.Add(req.SourceVolumeSerial);
            }

            // Persist any newly added destination roots back into the project as well
            if (targetProject.OffloadDestinationRoots.Count == 0 && req.DestinationRoots.Count > 0)
            {
                targetProject.OffloadDestinationRoots = req.DestinationRoots.ToList();
                foreach (var d in req.DestinationRoots)
                {
                    string s = _volumeManager.GetHardwareIdForPath(d);
                    if (!string.IsNullOrWhiteSpace(s)) targetProject.OffloadDestinationVolumeSerials[d] = s;
                }
            }

            PersistRealProjects();
            if (ReferenceEquals(targetProject, ActiveProject) && !OffloadKnownCameraNames.Contains(mem.CameraName))
                OffloadKnownCameraNames.Add(mem.CameraName);
        }

        [RelayCommand]
        private void AddRegexRenameRule()
        {
            OffloadRenameRules.Add(new RegexRenameRule
            {
                Pattern = "",
                Replacement = "",
                UseRegex = true,
                IgnoreCase = true,
                ApplyToFiles = true,
                ApplyToFolders = true,
                IncludeExtension = false,
                IsEnabled = true
            });
            OnPropertyChanged(nameof(OffloadRenameRulesBadgeText));
        }

        [RelayCommand]
        private async Task RemoveRegexRenameRuleAsync(RegexRenameRule? rule)
        {
            if (rule == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                "Delete rename rule?",
                $"Remove rename rule \"/{rule.Pattern}/ → {rule.Replacement}\"?",
                "Delete Rule");
            if (!ok) return;

            OffloadRenameRules.Remove(rule);
            OnPropertyChanged(nameof(OffloadRenameRulesBadgeText));
            RefreshCompactRenameLivePreview();
            _ = RunOffloadPreFlightAsync();
        }

        private void LoadSavedOffloadPresets()
        {
            _allOffloadPresets.Clear();
            foreach (var preset in _stateManager.LoadOffloadPresets())
            {
                _allOffloadPresets.Add(preset);
            }
            RebuildOffloadPresetsList();
        }

        private void RebuildOffloadPresetsList()
        {
            string? activeId = ActiveProject?.ProjectId;
            OffloadPresets.Clear();
            foreach (var p in _allOffloadPresets)
            {
                if (p.IsGlobal || (!string.IsNullOrEmpty(activeId) && string.Equals(p.ProjectId, activeId, StringComparison.OrdinalIgnoreCase)))
                {
                    OffloadPresets.Add(p);
                }
            }
        }

        private void ApplyOffloadPreset(OffloadPreset preset)
        {
            var activeVols = ActiveVolumes.ToList();
            OffloadDestinationRoots.Clear();
            foreach (var root in preset.DestinationRoots)
            {
                preset.DestinationVolumeSerials.TryGetValue(root, out string? serial);
                string resolved = VolumeManager.RemapPathRoot(root, serial, activeVols);
                if (!OffloadDestinationRoots.Any(d => string.Equals(d, resolved, StringComparison.OrdinalIgnoreCase)))
                {
                    OffloadDestinationRoots.Add(resolved);
                }
            }

            OffloadFolderTemplate = string.IsNullOrWhiteSpace(preset.FolderTokenTemplate)
                ? "{Project}/Day{ShootDay}/{Cam}_{Roll}"
                : preset.FolderTokenTemplate;
            if (!string.IsNullOrWhiteSpace(preset.DefaultCamera))
                OffloadCameraLabel = preset.DefaultCamera;
            OffloadVerificationMode = MatchVerificationOption(preset.VerificationMode);
            OffloadAutoEjectSource = preset.AutoEjectSource;
            OffloadDoubleVerifySource = preset.DoubleVerifySource;
            OffloadSkipExistingVerified = preset.SkipExistingVerified;

            ShowGlobalStatus($"Loaded Offload Preset '{preset.Name}' ({OffloadDestinationRoots.Count} destination(s)).");
            _ = RunOffloadPreFlightAsync();
        }

        [RelayCommand]
        private void SaveCurrentOffloadPreset()
        {
            string name = OffloadPresetNameInput?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"{ActiveProject?.Name ?? "Standard"} Offload ({OffloadDestinationRoots.Count}x)";
            }

            if (OffloadDestinationRoots.Count == 0)
            {
                ShowGlobalStatus("Add at least 1 destination drive before saving an Offload Preset.");
                return;
            }

            var serials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in OffloadDestinationRoots)
            {
                string s = _volumeManager.GetSerialForPath(d);
                if (!string.IsNullOrWhiteSpace(s)) serials[d] = s;
            }

            var existing = _allOffloadPresets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.ProjectId = ActiveProject?.ProjectId;
                existing.DestinationRoots = OffloadDestinationRoots.ToList();
                existing.DestinationVolumeSerials = serials;
                existing.FolderTokenTemplate = OffloadFolderTemplate;
                existing.DefaultCamera = OffloadCameraLabel;
                existing.VerificationMode = OffloadVerificationMode;
                existing.AutoEjectSource = OffloadAutoEjectSource;
                existing.DoubleVerifySource = OffloadDoubleVerifySource;
                existing.SkipExistingVerified = OffloadSkipExistingVerified;
            }
            else
            {
                _allOffloadPresets.Add(new OffloadPreset
                {
                    Name = name,
                    ProjectId = ActiveProject?.ProjectId,
                    DestinationRoots = OffloadDestinationRoots.ToList(),
                    DestinationVolumeSerials = serials,
                    FolderTokenTemplate = OffloadFolderTemplate,
                    DefaultCamera = OffloadCameraLabel,
                    VerificationMode = OffloadVerificationMode,
                    AutoEjectSource = OffloadAutoEjectSource,
                    DoubleVerifySource = OffloadDoubleVerifySource,
                    SkipExistingVerified = OffloadSkipExistingVerified
                });
            }

            _stateManager.SaveOffloadPresets(_allOffloadPresets);
            RebuildOffloadPresetsList();
            OffloadPresetNameInput = string.Empty;
            ShowGlobalStatus($"Saved Offload Preset '{name}'.");
        }

        [RelayCommand]
        private async Task DeleteSelectedOffloadPresetAsync()
        {
            if (SelectedOffloadPreset == null) return;
            string name = SelectedOffloadPreset.Name;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Delete preset \"{name}\"?",
                $"Permanently delete Offload Preset \"{name}\"?",
                "Delete Preset");
            if (!ok) return;

            _allOffloadPresets.Remove(SelectedOffloadPreset);
            SelectedOffloadPreset = null;
            _stateManager.SaveOffloadPresets(_allOffloadPresets);
            RebuildOffloadPresetsList();
            ShowGlobalStatus($"Deleted Offload Preset '{name}'.");
        }

        [RelayCommand]
        private void InsertOffloadToken(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return;
            if (string.IsNullOrWhiteSpace(OffloadFolderTemplate))
                OffloadFolderTemplate = token;
            else if (OffloadFolderTemplate.EndsWith('/') || OffloadFolderTemplate.EndsWith('\\') || OffloadFolderTemplate.EndsWith('_'))
                OffloadFolderTemplate += token;
            else
                OffloadFolderTemplate += "/" + token;
        }

        public void SetOffloadSourcePath(string? rawPath)
        {
            if (!HasRealActiveProject)
            {
                ShowGlobalStatus("Select or create a project first before setting an Offload source.");
                return;
            }
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            try
            {
                string full = Path.GetFullPath(rawPath.Trim());
                if (File.Exists(full)) full = Path.GetDirectoryName(full) ?? full;
                string? root = Path.GetPathRoot(full);
                if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                    full = Path.TrimEndingDirectorySeparator(full);

                OffloadSourcePath = full;
                HasOffloadSource = true;

                // 1. Check project card-serial memory first (smart autocomplete!)
                string cardSerial = _volumeManager.GetSerialForPath(full);
                var rememberedBySerial = (!string.IsNullOrWhiteSpace(cardSerial) && cardSerial != "UNKNOWN" && ActiveProject != null)
                    ? ActiveProject.CameraMemories.FirstOrDefault(m => m.KnownCardSerials.Contains(cardSerial, StringComparer.OrdinalIgnoreCase))
                    : null;

                if (rememberedBySerial != null)
                {
                    _suppressCameraLookup = true;
                    try
                    {
                        OffloadCameraLabel = rememberedBySerial.CameraName;
                        OffloadCameraModel = rememberedBySerial.CameraModel;
                        if (!string.IsNullOrWhiteSpace(rememberedBySerial.FolderTokenTemplate))
                            OffloadFolderTemplate = rememberedBySerial.FolderTokenTemplate;
                        if (!string.IsNullOrWhiteSpace(rememberedBySerial.LastRollLabel))
                            OffloadRollLabel = rememberedBySerial.ComputeNextRoll();
                        OffloadRenameRules.Clear();
                        foreach (var r in rememberedBySerial.RenameRules) OffloadRenameRules.Add(r);
                    }
                    finally { _suppressCameraLookup = false; }
                }

                // 2. Auto-detect Camera Brand/Model, Read-Only state, scan selectable files & check if card is already backed up!
                var destSnapshot = OffloadDestinationRoots.ToList();
                _ = Task.Run(() =>
                {
                    var det = CameraCardDetector.DetectCard(full);
                    var bkp = CameraCardDetector.CheckIfCardAlreadyBackedUp(full, destSnapshot);
                    var scannedFiles = SimultaneousOffloadEngine.ScanSelectableFiles(full);
                    Dispatcher.UIThread.Post(() =>
                    {
                        OffloadDetectedCameraText = det.DisplayLabel;
                        HasOffloadDetectedCamera = !string.IsNullOrWhiteSpace(det.Brand);
                        if (rememberedBySerial == null && !string.IsNullOrWhiteSpace(det.SuggestedCameraName))
                        {
                            OffloadCameraModel = det.DisplayLabel;
                            if (string.IsNullOrWhiteSpace(OffloadCameraLabel) || OffloadCameraLabel == "CamA")
                                OffloadCameraLabel = det.SuggestedCameraName;
                        }

                        OffloadReadOnlyWarning = det.ReadOnlyWarning;
                        HasOffloadReadOnlyWarning = det.IsReadOnly;

                        OffloadBackupCheckMessage = bkp.SummaryMessage;
                        OffloadBackupCheckColor = bkp.BadgeColor;
                        HasOffloadBackupCheck = !string.IsNullOrWhiteSpace(bkp.SummaryMessage);
                        _lastBackupCheckState = bkp.State;
                        IsBackupPromptOpen = false;

                        ApplySplitCardCoverageToScannedFiles(full, scannedFiles);
                        OffloadSelectableFiles.Clear();
                        foreach (var sf in scannedFiles)
                        {
                            sf.SelectionOrContextChanged += OnOffloadFileSelectionOrContextChanged;
                            OffloadSelectableFiles.Add(sf);
                        }
                        OffloadFileFilterText = string.Empty;
                        RebuildFilteredOffloadFiles();
                        RefreshOffloadFilePreviews();
                        EvaluateCurrentSplitCardCoverage();
                    });
                });

                UpdateOffloadPreview();
                _ = RunOffloadPreFlightAsync();
            }
            catch (Exception ex)
            {
                ShowGlobalStatus($"Invalid source path: {ex.Message}");
            }
        }

        [RelayCommand]
        private void ClearOffloadSource()
        {
            OffloadSourcePath = string.Empty;
            HasOffloadSource = false;
            HasOffloadDetectedCamera = false;
            OffloadDetectedCameraText = string.Empty;
            HasOffloadReadOnlyWarning = false;
            OffloadReadOnlyWarning = string.Empty;
            HasOffloadBackupCheck = false;
            OffloadBackupCheckMessage = string.Empty;
            OffloadRenamePreviews.Clear();
            OffloadSelectableFiles.Clear();
            FilteredOffloadSelectableFiles.Clear();
            IsOffloadFilePickerOpen = false;
            OffloadFileFilterText = string.Empty;
            OffloadBatchContextFolder = string.Empty;
            OffloadFileSelectionButtonText = "☰ Select Files & Context Folders";
            OffloadSourceSummary = "Drop a camera card or folder to scan";
            CanStartOffload = false;
            UpdateOffloadPreview();
            _ = RunOffloadPreFlightAsync();
        }

        public void AddOffloadDestinationRoot(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            try
            {
                string full = Path.GetFullPath(rawPath.Trim());
                if (File.Exists(full)) full = Path.GetDirectoryName(full) ?? full;
                string? root = Path.GetPathRoot(full);
                if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                    full = Path.TrimEndingDirectorySeparator(full);

                if (!OffloadDestinationRoots.Any(d => string.Equals(d, full, StringComparison.OrdinalIgnoreCase)))
                {
                    OffloadDestinationRoots.Add(full);
                    _ = RunOffloadPreFlightAsync();
                }
            }
            catch (Exception ex)
            {
                ShowGlobalStatus($"Invalid destination path: {ex.Message}");
            }
        }

        [RelayCommand]
        private async Task RemoveOffloadDestinationAsync(string? rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                "Remove backup destination?",
                $"Remove '{rootPath}' from active offload destinations?\n\nExisting files on the drive will not be deleted.",
                "Remove");
            if (!ok) return;

            var match = OffloadDestinationRoots.FirstOrDefault(d => string.Equals(d, rootPath, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                OffloadDestinationRoots.Remove(match);
                _ = RunOffloadPreFlightAsync();
            }
        }

        private OffloadRequest BuildCurrentOffloadRequest()
        {
            var settings = _stateManager.LoadSettings();
            int retries = int.TryParse(settings.HashRetries, out int r) && r > 0 ? r : 3;

            var selectedFiles = OffloadSelectableFiles.Where(f => f.IsSelected).ToList();
            bool isPartialSelection = OffloadSelectableFiles.Count > 0 && selectedFiles.Count < OffloadSelectableFiles.Count;
            bool splitCoverageUnlocksFakeFormat = !isPartialSelection || EvaluateCurrentSplitCardCoverage().CanUnlockFakeFormat;
            var contextMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sf in selectedFiles)
            {
                if (!string.IsNullOrWhiteSpace(sf.ContextFolder))
                {
                    contextMap[sf.RelativePath] = sf.ContextFolder.Trim();
                }
            }

            var customAutofill = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (ActiveProject?.CustomAutofillFields != null)
            {
                foreach (var cf in ActiveProject.CustomAutofillFields)
                {
                    if (!string.IsNullOrWhiteSpace(cf.Key))
                        customAutofill[cf.Key.Trim()] = cf.Value ?? string.Empty;
                }
            }

            string srcHwId = _volumeManager.GetHardwareIdForPath(OffloadSourcePath);
            return new OffloadRequest
            {
                CustomOffloadName = OffloadCustomName?.Trim() ?? string.Empty,
                SourcePath = OffloadSourcePath,
                SourceVolumeSerial = srcHwId,
                SourceHardwareSerial = srcHwId,
                CustomAutofillValues = customAutofill,
                DestinationRoots = OffloadDestinationRoots.ToList(),
                FolderTokenTemplate = OffloadFolderTemplate,
                CameraLabel = string.IsNullOrWhiteSpace(OffloadCameraLabel) ? "CamA" : OffloadCameraLabel.Trim(),
                CameraModel = OffloadCameraModel?.Trim() ?? string.Empty,
                RollLabel = string.IsNullOrWhiteSpace(OffloadRollLabel) ? "001" : OffloadRollLabel.Trim(),
                VerificationMode = OffloadVerificationMode,
                VerificationTiming = OffloadVerificationTiming,
                PartialFilePolicy = ResolveSelectedPartialFilePolicy(),
                IgnoreHiddenFiles = OffloadIgnoreHiddenFiles,
                HiddenIgnorePatterns = ActiveProject?.OffloadHiddenIgnorePatterns?.ToList() ?? OffloadHiddenFileDefaults.CreateDefaultList(),
                AutoEjectSource = OffloadAutoEjectSource,
                // Track A5: Unlock Parashoot Fake-Format on partial offload ONLY when 100% of card clips will be verified (>=2x)!
                FakeFormatBeforeEject = OffloadFakeFormatBeforeEject && splitCoverageUnlocksFakeFormat,
                RequireTwoTargetsForFakeFormat = OffloadRequireTwoTargetsForFakeFormat,
                AllowSubfolderFakeFormat = OffloadAllowSubfolderFakeFormat,
                DoubleVerifySource = OffloadDoubleVerifySource,
                SkipExistingVerified = OffloadSkipExistingVerified,
                HashRetries = retries,
                RenameRules = OffloadRenameRules.ToList(),
                SelectedRelativePaths = isPartialSelection ? selectedFiles.Select(f => f.RelativePath).ToList() : new List<string>(),
                PerFileContextFolders = contextMap,
                ProjectId = ActiveProject?.ProjectId ?? string.Empty,
                ProjectName = ActiveProject?.Name ?? "Untitled Production",
                ShootDayNumber = ActiveProject?.ShootDayNumber ?? 1,
                ShootDayName = ActiveProject?.ActiveShootDayName ?? string.Empty,
                ShootDayDisplay = ActiveProject?.ShootDayDisplay ?? "Day 01",
                ShootDateIso = ActiveProject?.ActiveShootDayDateIso ?? DateTime.Now.ToString("yyyy-MM-dd"),
                OperatorName = !string.IsNullOrWhiteSpace(ActiveProject?.DitOperator) ? ActiveProject.DitOperator : OperatorName
            };
        }

        partial void OnOffloadFileFilterTextChanged(string value) => RebuildFilteredOffloadFiles();
        partial void OnOffloadFileFilterUseRegexChanged(bool value) => RebuildFilteredOffloadFiles();

        private void RebuildFilteredOffloadFiles()
        {
            FilteredOffloadSelectableFiles.Clear();
            OffloadFileFilterError = string.Empty;
            HasOffloadFileFilterError = false;

            string q = OffloadFileFilterText?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(q))
            {
                foreach (var sf in OffloadSelectableFiles) FilteredOffloadSelectableFiles.Add(sf);
                return;
            }

            System.Text.RegularExpressions.Regex? rx = null;
            if (OffloadFileFilterUseRegex)
            {
                try
                {
                    rx = new System.Text.RegularExpressions.Regex(
                        q,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                        TimeSpan.FromMilliseconds(150));
                }
                catch (ArgumentException ex)
                {
                    // Auto-support familiar wildcard/glob syntax like "*.wav" or "*_C0??.braw" when it isn't valid pure regex!
                    if (q.Contains('*') || q.Contains('?'))
                    {
                        string globRegex = System.Text.RegularExpressions.Regex.Escape(q)
                            .Replace(@"\*", ".*")
                            .Replace(@"\?", ".");
                        rx = new System.Text.RegularExpressions.Regex(
                            globRegex,
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                            TimeSpan.FromMilliseconds(150));
                    }
                    else
                    {
                        OffloadFileFilterError = $"Invalid regex: {ex.Message}";
                        HasOffloadFileFilterError = true;
                    }
                }
            }
            else if (q.Contains('*') || q.Contains('?'))
            {
                string globRegex = System.Text.RegularExpressions.Regex.Escape(q)
                    .Replace(@"\*", ".*")
                    .Replace(@"\?", ".");
                rx = new System.Text.RegularExpressions.Regex(
                    globRegex,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                    TimeSpan.FromMilliseconds(150));
            }

            foreach (var sf in OffloadSelectableFiles)
            {
                bool matched;
                if (rx != null)
                {
                    try
                    {
                        matched = rx.IsMatch(sf.RelativePath) ||
                                  (!string.IsNullOrEmpty(sf.ContextFolder) && rx.IsMatch(sf.ContextFolder));
                    }
                    catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                    {
                        matched = false;
                    }
                }
                else
                {
                    matched = sf.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                              sf.ContextFolder.Contains(q, StringComparison.OrdinalIgnoreCase);
                }

                if (matched)
                {
                    FilteredOffloadSelectableFiles.Add(sf);
                }
            }
        }

        private void OnOffloadFileSelectionOrContextChanged()
        {
            if (_suppressFileSelectionRefresh) return;
            RefreshOffloadFilePreviews();
            EvaluateCurrentSplitCardCoverage();
            _ = RunOffloadPreFlightAsync();
        }

        private void RefreshOffloadFilePreviews()
        {
            int total = OffloadSelectableFiles.Count;
            var selected = OffloadSelectableFiles.Where(f => f.IsSelected).ToList();
            var contextMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sf in selected)
            {
                if (!string.IsNullOrWhiteSpace(sf.ContextFolder))
                    contextMap[sf.RelativePath] = sf.ContextFolder.Trim();
            }

            var tokenCtx = BuildCurrentOffloadRequest();
            var (targetBySource, renameVal) = RegexRenameEngine.ResolveBatchTargets(
                selected.Select(f => f.RelativePath),
                OffloadRenameRules.ToList(),
                contextMap,
                maxPreviewItems: 0,
                tokenContext: tokenCtx);

            OffloadRenameValidationError = renameVal.IsValid ? string.Empty : renameVal.ErrorMessage;

            foreach (var sf in OffloadSelectableFiles)
            {
                sf.PreviewTargetPath = sf.IsSelected && targetBySource.TryGetValue(sf.RelativePath, out var target)
                    ? target
                    : "(skipped)";
            }

            int distinctContexts = contextMap.Values
                .Select(RegexRenameEngine.NormalizeContextSubPath)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            OffloadFileSelectionButtonText = total == 0
                ? "☰ Select Files & Context Folders"
                : distinctContexts > 0
                    ? $"☰ Files & Contexts ({selected.Count}/{total} • {distinctContexts} folder(s))"
                    : $"☰ Select Files & Contexts ({selected.Count}/{total})";
        }

        [RelayCommand]
        private void ToggleOffloadFilePicker()
        {
            IsOffloadFilePickerOpen = !IsOffloadFilePickerOpen;
            if (IsOffloadFilePickerOpen) RefreshOffloadFilePreviews();
        }

        [RelayCommand]
        private void SelectAllOffloadFiles()
        {
            _suppressFileSelectionRefresh = true;
            try
            {
                foreach (var sf in FilteredOffloadSelectableFiles) sf.IsSelected = true;
            }
            finally { _suppressFileSelectionRefresh = false; }
            RefreshOffloadFilePreviews();
            _ = RunOffloadPreFlightAsync();
        }

        [RelayCommand]
        private void SelectNoOffloadFiles()
        {
            _suppressFileSelectionRefresh = true;
            try
            {
                foreach (var sf in FilteredOffloadSelectableFiles) sf.IsSelected = false;
            }
            finally { _suppressFileSelectionRefresh = false; }
            RefreshOffloadFilePreviews();
            _ = RunOffloadPreFlightAsync();
        }

        [RelayCommand]
        private void AssignBatchContextToSelectedFiles()
        {
            string ctx = OffloadBatchContextFolder?.Trim() ?? string.Empty;
            _suppressFileSelectionRefresh = true;
            try
            {
                foreach (var sf in FilteredOffloadSelectableFiles.Where(f => f.IsSelected))
                {
                    sf.ContextFolder = ctx;
                }
            }
            finally { _suppressFileSelectionRefresh = false; }
            RefreshOffloadFilePreviews();
            _ = RunOffloadPreFlightAsync();
        }

        [RelayCommand]
        private void ClearBatchContextOnSelectedFiles()
        {
            _suppressFileSelectionRefresh = true;
            try
            {
                foreach (var sf in FilteredOffloadSelectableFiles.Where(f => f.IsSelected))
                {
                    sf.ContextFolder = string.Empty;
                }
            }
            finally { _suppressFileSelectionRefresh = false; }
            RefreshOffloadFilePreviews();
            _ = RunOffloadPreFlightAsync();
        }

        private void UpdateOffloadPreview()
        {
            var req = BuildCurrentOffloadRequest();
            OffloadResolvedPreview = OffloadTokenResolver.ResolveRelativePath(req);
        }

        private bool _offloadPreFlightRerunPending;
        private OffloadPreFlightResult? _lastOffloadPreFlightResult;

        [RelayCommand]
        private async Task RunOffloadPreFlightAsync()
        {
            if (IsRunningOffloadPreFlight)
            {
                _offloadPreFlightRerunPending = true;
                return;
            }

            IsRunningOffloadPreFlight = true;
            try
            {
                do
                {
                    _offloadPreFlightRerunPending = false;
                    UpdateOffloadPreview();

                    var req = BuildCurrentOffloadRequest();
                    var result = await Task.Run(() => _offloadEngine.RunPreFlight(req));
                    _lastOffloadPreFlightResult = result;

                    OffloadResolvedPreview = result.ResolvedRelativeSubPath;
                    OffloadSourceSummary = HasOffloadSource ? result.SourceSummary : "Drop a camera card or folder to scan";

                    OffloadDestinationChecks.Clear();
                    if (result.Destinations.Count > 0)
                    {
                        foreach (var dc in result.Destinations) OffloadDestinationChecks.Add(dc);
                    }
                    else
                    {
                        foreach (var root in OffloadDestinationRoots)
                        {
                            OffloadDestinationChecks.Add(new OffloadDestinationCheck
                            {
                                RootPath = root,
                                ResolvedTargetFolder = Path.Combine(root, result.ResolvedRelativeSubPath),
                                IsOnline = Directory.Exists(Path.GetPathRoot(root) ?? root),
                                HasEnoughSpace = true
                            });
                        }
                    }

                    OffloadPreFlightError = result.ErrorMessage;
                    HasOffloadPreFlightError = !string.IsNullOrWhiteSpace(result.ErrorMessage) && (HasOffloadSource || OffloadDestinationRoots.Count > 0);
                    CanStartOffload = result.CanProceed;

                    // Refresh live Regex Rename Before -> After preview (with per-folder counters & context routing!)
                    RefreshOffloadFilePreviews();
                    OffloadRenamePreviews.Clear();
                    if (HasOffloadSource && Directory.Exists(OffloadSourcePath) &&
                        (OffloadRenameRules.Any(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern)) || req.PerFileContextFolders.Count > 0))
                    {
                        var sampleRel = OffloadSelectableFiles.Count > 0
                            ? OffloadSelectableFiles.Where(f => f.IsSelected).Take(25).Select(f => f.RelativePath).ToList()
                            : await Task.Run(() =>
                                Directory.EnumerateFiles(OffloadSourcePath, "*", SearchOption.AllDirectories)
                                    .Take(25)
                                    .Select(f => Path.GetRelativePath(OffloadSourcePath, f))
                                    .ToList());
                        var prev = RegexRenameEngine.ValidateAndPreview(sampleRel, OffloadRenameRules.ToList(), 15, req.PerFileContextFolders, req);
                        foreach (var item in prev.Previews) OffloadRenamePreviews.Add(item);
                    }
                }
                while (_offloadPreFlightRerunPending);
            }
            finally
            {
                IsRunningOffloadPreFlight = false;
                NotifyOffloadReadySummaryChanged();
            }
        }

        [RelayCommand]
        private async Task StartOffloadAsync()
        {
            await RunOffloadPreFlightAsync();
            if (!CanStartOffload)
            {
                ShowGlobalStatus(string.IsNullOrWhiteSpace(OffloadPreFlightError) ? "Pre-flight check failed." : OffloadPreFlightError);
                return;
            }

            var pf = _lastOffloadPreFlightResult;
            int exactDups = pf?.ExactMatchingFilesOnTarget ?? 0;
            int nameConflicts = pf?.ConflictingFilesOnTarget ?? 0;
            bool isPartialSelection = OffloadSelectableFiles.Count > 0 &&
                                      OffloadSelectableFiles.Count(f => f.IsSelected) < OffloadSelectableFiles.Count;
            bool fullCardAlreadyBackedUp = !isPartialSelection &&
                (_lastBackupCheckState == CardBackupCheckState.PartiallyBackedUp ||
                 _lastBackupCheckState == CardBackupCheckState.FullyBackedUp);

            // ZERO-OVERWRITE POLICY: Prompt ONLY when one or more of the selected clips actually duplicate
            // or collide with existing files on a destination (or when an entire full card was already backed up).
            // Adding new non-overlapping clips into an existing roll folder proceeds cleanly without false prompts.
            if (nameConflicts > 0 || exactDups > 0 || fullCardAlreadyBackedUp)
            {
                int selectedCount = pf?.SourceFileCount ?? OffloadSelectableFiles.Count(f => f.IsSelected);

                if (nameConflicts > 0)
                {
                    string sample = pf != null && pf.SampleConflictNames.Count > 0
                        ? $" (e.g., {string.Join(", ", pf.SampleConflictNames)})"
                        : string.Empty;
                    BackupPromptTitle = $"DUPLICATE FILENAME COLLISION DETECTED ({nameConflicts} OF {selectedCount} SELECTED)";
                    BackupPromptMessage =
                        $"Destination check found {nameConflicts} selected clip(s) with the same filename{sample}" +
                        (exactDups > 0 ? $" plus {exactDups} identical duplicate clip(s)." : ".") +
                        " Filmrausch NEVER overwrites clips. Choose whether to keep conflicting clips alongside originals with a '_dup1' suffix (skipping verified identical duplicates) or offload into a New Roll (+1):";
                }
                else if (exactDups > 0)
                {
                    BackupPromptTitle = exactDups >= selectedCount
                        ? $"ALL {selectedCount} SELECTED CLIP(S) ALREADY EXIST ON DESTINATION"
                        : $"DUPLICATE CLIPS DETECTED ON DESTINATION ({exactDups} OF {selectedCount} SELECTED)";
                    BackupPromptMessage =
                        $"Destination check found {exactDups} of {selectedCount} selected clip(s) already present on the target drive(s). " +
                        "Filmrausch NEVER overwrites existing clips. Choose whether to skip verified identical files & copy only missing clips, or offload into a New Roll (+1):";
                }
                else
                {
                    IsBackupPromptPartial = _lastBackupCheckState != CardBackupCheckState.FullyBackedUp;
                    BackupPromptTitle = IsBackupPromptPartial
                        ? "CARD PARTIALLY BACKED UP ON DESTINATION DRIVES"
                        : "CARD ALREADY BACKED UP ON DESTINATION DRIVES";
                    BackupPromptMessage = !string.IsNullOrWhiteSpace(OffloadBackupCheckMessage)
                        ? $"{OffloadBackupCheckMessage} (Existing clips are never overwritten.)"
                        : "Existing clips from this card were found on one or more backup drives. Existing clips are never overwritten — choose how to proceed:";
                }

                IsBackupPromptOpen = true;
                return;
            }

            EnqueueValidatedOffload(skipExistingVerified: true, collisionPolicy: OffloadCollisionPolicy.AbortOnConflict);
        }

        [RelayCommand]
        private void BackupPromptResume()
        {
            IsBackupPromptOpen = false;
            // Non-destructive: verifies & skips identical duplicates, and if any different clip shares a name, saves as _dup1 without ever overwriting!
            EnqueueValidatedOffload(skipExistingVerified: true, collisionPolicy: OffloadCollisionPolicy.KeepBothWithSuffix);
        }

        [RelayCommand]
        private void BackupPromptKeepBothSeparate()
        {
            IsBackupPromptOpen = false;
            // Copies every selected clip while keeping any pre-existing files untouched by saving collisions as _dup1, _dup2...
            EnqueueValidatedOffload(skipExistingVerified: false, collisionPolicy: OffloadCollisionPolicy.KeepBothWithSuffix);
        }

        [RelayCommand]
        private async Task BackupPromptNewRollAsync()
        {
            IsBackupPromptOpen = false;
            OffloadRollLabel = OffloadTokenResolver.IncrementRollLabel(OffloadRollLabel);
            _lastBackupCheckState = CardBackupCheckState.NotBackedUp;
            await RunOffloadPreFlightAsync();
            if (CanStartOffload)
            {
                EnqueueValidatedOffload(skipExistingVerified: true, collisionPolicy: OffloadCollisionPolicy.AbortOnConflict);
            }
        }

        [RelayCommand]
        private void BackupPromptCancel()
        {
            IsBackupPromptOpen = false;
        }

        private void EnqueueValidatedOffload(
            bool skipExistingVerified,
            OffloadCollisionPolicy collisionPolicy = OffloadCollisionPolicy.AbortOnConflict)
        {
            ConfirmActiveProjectShootDayIfPending();

            var req = BuildCurrentOffloadRequest();
            req.SkipExistingVerified = skipExistingVerified;
            req.CollisionPolicy = collisionPolicy;
            PopulateOffloadRequestAutoProxy(req);
            HasActiveTransfer = true;

            var job = new SyncJob
            {
                Name = req.EffectiveJobName,
                OffloadRequest = req,
                ProjectId = req.ProjectId,
                ProjectName = req.ProjectName,
                ShootDay = req.ShootDayDisplay,
                VerificationMode = req.VerificationMode,
                HashRetries = req.HashRetries,
                Status = SyncJobStatus.Queued
            };

            _pipelineManager.Enqueue(job);
            RefreshPipelineUI();
            UpdateVolumeBusyLocks();
            ShowGlobalStatus($"Queued 1→{req.DestinationRoots.Count} Simultaneous Offload: {req.EffectiveJobName} ({OffloadSourceSummary}).");
        }

        private int _isDisposed;

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _isDisposed, 1) != 0) return;

            PersistProxyQueue(synchronous: true);
            PersistCloudQueue(synchronous: true);
            try { _lifetimeCts.Cancel(); } catch { }
            try { _dateRolloverTimer.Stop(); _dateRolloverTimer.Dispose(); } catch { }
            try { _activeTransferCts?.Cancel(); } catch { }
            try { _mhlVerifyCts?.Cancel(); } catch { }
            try { _cloudActiveCts?.Cancel(); } catch { }
            try { _cloudEngine.Dispose(); } catch { }
            try { DisposeProxyGenerator(); } catch { }
            try { _watchdogManager.Dispose(); } catch { }
            try { _lifetimeCts.Dispose(); } catch { }
        }

        // --- CLOUD DELIVERY (MILESTONE C) ---

        partial void OnSelectedCloudProviderOptionChanged(string value)
        {
            IsEditCloudRcloneProvider = value != null && value.StartsWith("Direct Cloud", StringComparison.OrdinalIgnoreCase);
            IsEditCloudS3Provider = value != null && value.StartsWith("S3", StringComparison.OrdinalIgnoreCase);
            IsEditCloudMountedProvider = !IsEditCloudRcloneProvider && !IsEditCloudS3Provider;
        }

        partial void OnEditCloudRcloneFolderLinkChanged(string value)
        {
            var parsed = RcloneService.ParseCloudFolderLink(value);
            if (!string.IsNullOrEmpty(parsed.GoogleDriveFolderId))
            {
                SelectedRcloneCloudKindOption = "Google Drive";
                EditCloudParsedLinkHint = $"✓ Detected Google Drive Folder ID: {parsed.GoogleDriveFolderId}";
            }
            else if (parsed.DetectedProviderKind == "dropbox")
            {
                SelectedRcloneCloudKindOption = "Dropbox";
                EditCloudParsedLinkHint = $"✓ Detected Dropbox path: /{parsed.RemoteSubPath}";
            }
            else if (parsed.DetectedProviderKind == "onedrive")
            {
                SelectedRcloneCloudKindOption = "OneDrive";
                EditCloudParsedLinkHint = "✓ Detected OneDrive link (specify optional sub-folder below)";
            }
            else
            {
                EditCloudParsedLinkHint = string.Empty;
            }
        }

        private int _rcloneRefreshGen;

        private void RefreshRcloneStatus() => _ = RefreshRcloneStatusAsync();

        private async Task RefreshRcloneStatusAsync()
        {
            int gen = System.Threading.Interlocked.Increment(ref _rcloneRefreshGen);
            var (installed, remotes) = await Task.Run(() =>
            {
                _rcloneService.RefreshAvailability();
                bool ok = _rcloneService.IsAvailable;
                var list = ok ? _rcloneService.ListConnectedRemotes() : new List<string>();
                return (ok, list);
            });

            if (gen != _rcloneRefreshGen) return;

            Dispatcher.UIThread.Post(() =>
            {
                IsRcloneInstalled = installed;
                ConnectedRcloneRemotes.Clear();
                foreach (var r in remotes)
                    ConnectedRcloneRemotes.Add(r);
                if (string.IsNullOrWhiteSpace(EditCloudRcloneRemote) && ConnectedRcloneRemotes.Count > 0)
                    EditCloudRcloneRemote = ConnectedRcloneRemotes[0];
            });
        }

        [RelayCommand]
        private async Task InstallRcloneAsync()
        {
            if (IsInstallingRclone) return;
            IsInstallingRclone = true;
            ShowGlobalStatus("Installing rclone via WinGet (one-time setup)...");
            try
            {
                var (ok, msg) = await _rcloneService.InstallRcloneViaWingetAsync();
                await RefreshRcloneStatusAsync();
                ShowGlobalStatus(msg);
            }
            finally
            {
                IsInstallingRclone = false;
            }
        }

        [RelayCommand]
        private async Task ConnectRcloneAccountAsync()
        {
            if (IsConnectingRclone) return;
            await RefreshRcloneStatusAsync();
            if (!IsRcloneInstalled)
            {
                ShowGlobalStatus("Install rclone first (click 'Install rclone' button).");
                return;
            }

            IsConnectingRclone = true;
            string kind = SelectedRcloneCloudKindOption switch
            {
                "Dropbox" => "dropbox",
                "OneDrive" => "onedrive",
                _ => "drive"
            };
            string remoteName = string.IsNullOrWhiteSpace(EditCloudNewRemoteName) ? $"filmrausch_{kind}" : EditCloudNewRemoteName.Trim();
            string clientId = EditCloudOAuthClientId?.Trim() ?? string.Empty;
            string clientSecret = EditCloudOAuthClientSecret?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(clientId) || !string.IsNullOrEmpty(clientSecret))
            {
                var s = _stateManager.LoadSettings();
                s.GoogleOAuthClientId = clientId;
                s.GoogleOAuthClientSecret = clientSecret;
                _stateManager.SaveSettings(s);
            }
            ShowGlobalStatus($"Opening browser for {SelectedRcloneCloudKindOption} OAuth login ('{remoteName}')...");
            try
            {
                var (ok, msg) = await _rcloneService.ConnectAccountInteractiveAsync(remoteName, kind, clientId, clientSecret);
                await RefreshRcloneStatusAsync();
                if (ok && ConnectedRcloneRemotes.Contains(remoteName))
                    EditCloudRcloneRemote = remoteName;
                ShowGlobalStatus(msg);
            }
            finally
            {
                IsConnectingRclone = false;
            }
        }

        partial void OnSelectedCloudBandwidthOptionChanged(string value)
        {
            _cloudMaxSpeedMBps = ParseBandwidthOptionMBps(value);
            var settings = _stateManager.LoadSettings();
            settings.CloudBandwidthLimitMBps = _cloudMaxSpeedMBps;
            _ = Task.Run(() => _stateManager.SaveSettings(settings));
        }

        private static double ParseBandwidthOptionMBps(string? opt)
        {
            if (string.IsNullOrWhiteSpace(opt) || opt.StartsWith("Unlimited", StringComparison.OrdinalIgnoreCase))
                return 0;
            string digits = new string(opt.TakeWhile(ch => char.IsDigit(ch) || ch == '.').ToArray());
            return double.TryParse(digits, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0;
        }

        [RelayCommand]
        private async Task DisconnectRcloneAccountAsync(string? remoteName)
        {
            if (string.IsNullOrWhiteSpace(remoteName)) return;
            bool confirmed = await Views.ConfirmActionDialog.ShowAsync(
                $"Disconnect cloud account \"{remoteName}\"?",
                $"Sign out and remove saved OAuth tokens for \"{remoteName}\"?\n\nFiles already uploaded to the cloud will not be deleted.",
                "Disconnect");
            if (!confirmed) return;

            var (ok, msg) = await _rcloneService.RemoveRemoteAsync(remoteName);
            await RefreshRcloneStatusAsync();
            if (string.Equals(EditCloudRcloneRemote, remoteName, StringComparison.OrdinalIgnoreCase))
                EditCloudRcloneRemote = ConnectedRcloneRemotes.FirstOrDefault() ?? string.Empty;
            ShowGlobalStatus(msg);
            if (!ok) Console.WriteLine($"[Cloud] {msg}");
        }

        private void LoadCloudDeliveryState()
        {
            var settings = _stateManager.LoadSettings();
            _cloudMaxSpeedMBps = settings.CloudBandwidthLimitMBps;
            SelectedCloudBandwidthOption = _cloudMaxSpeedMBps switch
            {
                <= 0.05 => CloudBandwidthOptions[0],
                <= 1.5 => CloudBandwidthOptions[1],
                <= 3.0 => CloudBandwidthOptions[2],
                <= 7.0 => CloudBandwidthOptions[3],
                <= 15.0 => CloudBandwidthOptions[4],
                <= 35.0 => CloudBandwidthOptions[5],
                _ => CloudBandwidthOptions[6]
            };

            _allCloudTargets.Clear();
            foreach (var t in _stateManager.LoadCloudTargets())
                _allCloudTargets.Add(t);
            RebuildCloudTargetsList();
            RefreshRcloneStatus();

            var savedQueue = _stateManager.LoadCloudQueue();
            CloudUploadQueue.Clear();
            foreach (var item in savedQueue)
            {
                if (item.Status == CloudUploadStatus.Uploading)
                    item.Status = CloudUploadStatus.Queued; // Recover cleanly after app restart
                CloudUploadQueue.Add(item);
            }
            UpdateCloudQueueStats();
        }

        private void RebuildCloudTargetsList()
        {
            // Strict Project Isolation (Option A):
            // - Real project active: show that project's targets + [GLOBAL] targets
            // - No Project active: show ONLY [GLOBAL] targets (never leak private project targets!)
            string? activeId = HasRealActiveProject ? ActiveProject?.ProjectId : null;
            CloudTargets.Clear();
            foreach (var t in _allCloudTargets)
            {
                if (t.IsGlobal || (!string.IsNullOrEmpty(activeId) && string.Equals(t.ProjectId, activeId, StringComparison.OrdinalIgnoreCase)))
                    CloudTargets.Add(t);
            }
            HasNoCloudTargets = CloudTargets.Count == 0;
            SyncOffloadAutoProxyCloudTargetChoices();
        }

        [RelayCommand]
        private void StartNewCloudTarget()
        {
            _editingCloudTargetId = null;
            CloudEditorTitle = "NEW CLOUD DELIVERY TARGET";
            EditCloudTargetName = "Google Drive — Editorial Proxies";
            SelectedCloudProviderOption = CloudProviderOptions[0];
            SelectedCloudScopeOption = HasRealActiveProject ? EditorScopeOptions[0] : EditorScopeOptions[1];
            RefreshRcloneStatus();
            EditCloudRcloneFolderLink = string.Empty;
            EditCloudRcloneSubPath = string.Empty;
            EditCloudParsedLinkHint = string.Empty;
            EditCloudDestPath = string.Empty;
            EditCloudS3Endpoint = string.Empty;
            EditCloudS3Bucket = string.Empty;
            EditCloudS3Region = "auto";
            EditCloudS3AccessKey = string.Empty;
            EditCloudS3SecretKey = string.Empty;
            EditCloudS3Prefix = string.Empty;
            EditCloudIncludeProxies = true;
            EditCloudIncludeLuts = true;
            EditCloudIncludeReports = true;
            CloudValidationError = string.Empty;
            HasCloudValidationError = false;
            IsCloudTargetEditorOpen = true;
        }

        [RelayCommand]
        private void EditCloudTarget(CloudDeliveryTarget? target)
        {
            if (target == null) return;
            _editingCloudTargetId = target.TargetId;
            CloudEditorTitle = $"EDIT CLOUD TARGET — {target.Name}";
            EditCloudTargetName = target.Name;
            SelectedCloudProviderOption = target.ProviderType switch
            {
                CloudProviderType.RcloneDirectCloud => CloudProviderOptions[0],
                CloudProviderType.S3Compatible => CloudProviderOptions[2],
                _ => CloudProviderOptions[1]
            };
            SelectedCloudScopeOption = target.IsGlobal ? EditorScopeOptions[1] : EditorScopeOptions[0];
            RefreshRcloneStatus();
            EditCloudRcloneRemote = target.RcloneRemoteName;
            SelectedRcloneCloudKindOption = target.RcloneCloudKind switch
            {
                "dropbox" => "Dropbox",
                "onedrive" => "OneDrive",
                _ => "Google Drive"
            };
            EditCloudRcloneFolderLink = target.RcloneFolderLink;
            EditCloudRcloneSubPath = target.RcloneRemoteSubPath;
            EditCloudDestPath = target.DestinationPath;
            EditCloudS3Endpoint = target.S3EndpointUrl;
            EditCloudS3Bucket = target.S3BucketName;
            EditCloudS3Region = target.S3Region;
            EditCloudS3AccessKey = target.S3AccessKeyId;
            EditCloudS3SecretKey = target.S3SecretAccessKey;
            EditCloudS3Prefix = target.S3KeyPrefix;
            EditCloudIncludeProxies = target.IncludeProxies;
            EditCloudIncludeLuts = target.IncludeLutsAndSound;
            EditCloudIncludeReports = target.IncludeDailyReports;
            CloudValidationError = string.Empty;
            HasCloudValidationError = false;
            IsCloudTargetEditorOpen = true;
        }

        [RelayCommand]
        private void CancelCloudTargetEditor() => IsCloudTargetEditorOpen = false;

        [RelayCommand]
        private void SaveCloudTarget()
        {
            CloudValidationError = string.Empty;
            HasCloudValidationError = false;

            string name = EditCloudTargetName?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                CloudValidationError = "Please enter a name for this Cloud Delivery target.";
                HasCloudValidationError = true;
                return;
            }

            var provider = IsEditCloudRcloneProvider
                ? CloudProviderType.RcloneDirectCloud
                : (IsEditCloudS3Provider ? CloudProviderType.S3Compatible : CloudProviderType.MountedCloudFolder);

            if (provider == CloudProviderType.RcloneDirectCloud && string.IsNullOrWhiteSpace(EditCloudRcloneRemote))
            {
                CloudValidationError = "Connect or select a cloud account (e.g., Google Drive / Dropbox / OneDrive) first.";
                HasCloudValidationError = true;
                return;
            }
            if (provider == CloudProviderType.MountedCloudFolder && string.IsNullOrWhiteSpace(EditCloudDestPath))
            {
                CloudValidationError = "Please select a mounted cloud folder (e.g., G:\\Editorial_Proxies).";
                HasCloudValidationError = true;
                return;
            }
            if (provider == CloudProviderType.S3Compatible &&
                (string.IsNullOrWhiteSpace(EditCloudS3Endpoint) || string.IsNullOrWhiteSpace(EditCloudS3Bucket) ||
                 string.IsNullOrWhiteSpace(EditCloudS3AccessKey) || string.IsNullOrWhiteSpace(EditCloudS3SecretKey)))
            {
                CloudValidationError = "Please enter Endpoint URL, Bucket Name, Access Key ID, and Secret Access Key.";
                HasCloudValidationError = true;
                return;
            }

            string rcloneKind = SelectedRcloneCloudKindOption switch
            {
                "Dropbox" => "dropbox",
                "OneDrive" => "onedrive",
                _ => "drive"
            };

            string? projectId = SelectedCloudScopeOption == EditorScopeOptions[1] ? null : ActiveProject?.ProjectId;

            if (!string.IsNullOrEmpty(_editingCloudTargetId))
            {
                var existing = _allCloudTargets.FirstOrDefault(t => t.TargetId == _editingCloudTargetId);
                if (existing != null)
                {
                    existing.Name = name;
                    existing.ProjectId = projectId;
                    existing.ProviderType = provider;
                    existing.RcloneRemoteName = EditCloudRcloneRemote?.Trim() ?? string.Empty;
                    existing.RcloneCloudKind = rcloneKind;
                    existing.RcloneFolderLink = EditCloudRcloneFolderLink?.Trim() ?? string.Empty;
                    existing.RcloneRemoteSubPath = EditCloudRcloneSubPath?.Trim() ?? string.Empty;
                    existing.DestinationPath = EditCloudDestPath?.Trim() ?? string.Empty;
                    existing.S3EndpointUrl = EditCloudS3Endpoint?.Trim() ?? string.Empty;
                    existing.S3BucketName = EditCloudS3Bucket?.Trim() ?? string.Empty;
                    existing.S3Region = string.IsNullOrWhiteSpace(EditCloudS3Region) ? "auto" : EditCloudS3Region.Trim();
                    existing.S3AccessKeyId = EditCloudS3AccessKey?.Trim() ?? string.Empty;
                    existing.S3SecretAccessKey = EditCloudS3SecretKey?.Trim() ?? string.Empty;
                    existing.S3KeyPrefix = EditCloudS3Prefix?.Trim() ?? string.Empty;
                    existing.IncludeProxies = EditCloudIncludeProxies;
                    existing.IncludeLutsAndSound = EditCloudIncludeLuts;
                    existing.IncludeDailyReports = EditCloudIncludeReports;
                }
            }
            else
            {
                _allCloudTargets.Add(new CloudDeliveryTarget
                {
                    Name = name,
                    ProjectId = projectId,
                    ProviderType = provider,
                    RcloneRemoteName = EditCloudRcloneRemote?.Trim() ?? string.Empty,
                    RcloneCloudKind = rcloneKind,
                    RcloneFolderLink = EditCloudRcloneFolderLink?.Trim() ?? string.Empty,
                    RcloneRemoteSubPath = EditCloudRcloneSubPath?.Trim() ?? string.Empty,
                    DestinationPath = EditCloudDestPath?.Trim() ?? string.Empty,
                    S3EndpointUrl = EditCloudS3Endpoint?.Trim() ?? string.Empty,
                    S3BucketName = EditCloudS3Bucket?.Trim() ?? string.Empty,
                    S3Region = string.IsNullOrWhiteSpace(EditCloudS3Region) ? "auto" : EditCloudS3Region.Trim(),
                    S3AccessKeyId = EditCloudS3AccessKey?.Trim() ?? string.Empty,
                    S3SecretAccessKey = EditCloudS3SecretKey?.Trim() ?? string.Empty,
                    S3KeyPrefix = EditCloudS3Prefix?.Trim() ?? string.Empty,
                    IncludeProxies = EditCloudIncludeProxies,
                    IncludeLutsAndSound = EditCloudIncludeLuts,
                    IncludeDailyReports = EditCloudIncludeReports
                });
            }

            _stateManager.SaveCloudTargets(_allCloudTargets);
            RebuildCloudTargetsList();
            IsCloudTargetEditorOpen = false;
            ShowGlobalStatus($"Saved Cloud Delivery target '{name}'.");
        }

        [RelayCommand]
        private async Task DeleteCloudTargetAsync(CloudDeliveryTarget? target)
        {
            if (target == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Delete Cloud Target \"{target.Name}\"?",
                $"Remove Cloud Delivery target \"{target.Name}\"?\n\nFiles already uploaded to the cloud will not be deleted.",
                "Delete Target");
            if (!ok) return;

            _allCloudTargets.Remove(target);
            _stateManager.SaveCloudTargets(_allCloudTargets);
            RebuildCloudTargetsList();
            ShowGlobalStatus($"Deleted Cloud Delivery target '{target.Name}'.");
        }

        public async Task EnqueueDroppedPathForCloudAsync(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            var enabledTargets = CloudTargets.Where(t => t.IsEnabled).ToList();
            if (enabledTargets.Count == 0)
            {
                ShowGlobalStatus("Add and enable at least one Cloud Delivery target before queuing files.");
                return;
            }

            var settings = _stateManager.LoadSettings();
            double threshold = double.TryParse(settings.BitrateThreshold, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double mbps) && mbps > 0 ? mbps : 12.0;
            string daySub = ActiveProject != null ? $"{ActiveProject.Name}/Day{ActiveProject.ShootDayNumber:D2}" : "Global";

            int added = 0;
            await Task.Run(() =>
            {
                foreach (var target in enabledTargets)
                {
                    var files = _cloudEngine.CollectEligibleFiles(rawPath, target, threshold, daySub);
                    foreach (var (srcFull, relKey, sizeBytes) in files)
                    {
                        var item = new CloudUploadItem
                        {
                            TargetId = target.TargetId,
                            TargetName = target.Name,
                            ProjectId = ActiveProject?.ProjectId ?? string.Empty,
                            SourceFilePath = srcFull,
                            RelativeTargetKey = relKey,
                            FileName = Path.GetFileName(srcFull),
                            SizeBytes = sizeBytes,
                            Status = CloudUploadStatus.Queued
                        };
                        added++;
                        Dispatcher.UIThread.Post(() =>
                        {
                            lock (_cloudQueueLock) { CloudUploadQueue.Insert(0, item); }
                        });
                    }
                }
            });

            PersistCloudQueue();
            UpdateCloudQueueStats();
            ShowGlobalStatus(added > 0
                ? $"Queued {added} deliverable file(s) for background Cloud Delivery."
                : "No eligible Proxies, LUTs, Sound, or Report files found (heavy RAW is automatically excluded).");
        }

        [RelayCommand]
        private async Task SendActiveDailyPdfToCloudAsync()
        {
            var reportTargets = CloudTargets.Where(t => t.IsEnabled && t.IncludeDailyReports).ToList();
            if (reportTargets.Count == 0)
            {
                ShowGlobalStatus("No enabled Cloud Delivery target with 'Daily PDFs' checked. Configure one in the Cloud Delivery tab first.");
                NavigateTo("Cloud");
                return;
            }

            var selected = TransferHistory.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0)
            {
                ShowGlobalStatus("Select at least one transfer run in Reports & History to send as a Daily PDF.");
                return;
            }

            IsExportingReport = true;
            try
            {
                string reportsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FilmrauschDITSuite", "Reports");
                Directory.CreateDirectory(reportsDir);
                string pdfPath = Path.Combine(reportsDir, BuildDefaultReportBaseName() + ".pdf");

                var proj = ActiveProject;
                var opts = new DailyReportOptions
                {
                    ProjectName = proj?.Name ?? selected[0].ProjectName,
                    ShootDayDisplay = proj?.ShootDayDisplay ?? selected[0].ShootDayLabel,
                    ShootDateDisplay = proj?.ActiveShootDayDateDisplay ?? selected[0].DateDisplay,
                    ProductionCompany = proj?.ProductionCompany ?? selected[0].ProductionCompany,
                    Client = proj?.Client ?? selected[0].Client,
                    Director = proj?.Director ?? selected[0].Director,
                    Cinematographer = proj?.Cinematographer ?? selected[0].Cinematographer,
                    DitOperator = !string.IsNullOrWhiteSpace(proj?.DitOperator) ? proj.DitOperator : OperatorName,
                    CustomLogoPath = proj?.CustomLogoPath ?? selected[0].CustomLogoPath,
                    IncludeFileDetails = ReportIncludeFileDetails,
                    IncludeFourFrameStrips = ReportIncludeFourFrameStrips,
                    StripFrameCount = Math.Clamp((int)Math.Round(ReportStripFrameCount ?? 4m), 1, 12),
                    DensityMode = ReportUseCompactTablePdf ? ReportDensityMode.CompactTable : ReportDensityMode.CompactWithStrips
                };

                await Task.Run(() => _reportExporter.ExportDailyPdf(selected, opts, pdfPath));

                string daySub = ActiveProject != null ? $"{ActiveProject.Name}/Day{ActiveProject.ShootDayNumber:D2}/Reports" : "Reports";
                var fi = new FileInfo(pdfPath);
                foreach (var target in reportTargets)
                {
                    var item = new CloudUploadItem
                    {
                        TargetId = target.TargetId,
                        TargetName = target.Name,
                        ProjectId = ActiveProject?.ProjectId ?? string.Empty,
                        SourceFilePath = pdfPath,
                        RelativeTargetKey = $"{daySub}/{fi.Name}",
                        FileName = fi.Name,
                        SizeBytes = fi.Length,
                        Status = CloudUploadStatus.Queued
                    };
                    lock (_cloudQueueLock) { CloudUploadQueue.Insert(0, item); }
                }

                PersistCloudQueue();
                UpdateCloudQueueStats();
                ShowGlobalStatus($"Queued Daily PDF '{fi.Name}' to {reportTargets.Count} Cloud Delivery target(s).");
            }
            catch (Exception ex)
            {
                ShowGlobalStatus($"Failed to queue Daily PDF for Cloud: {ex.Message}");
            }
            finally
            {
                IsExportingReport = false;
            }
        }

        [RelayCommand]
        private void ToggleCloudPause()
        {
            IsCloudPaused = !IsCloudPaused;
            if (IsCloudPaused)
            {
                _cloudPauseGate.Pause();
                CloudPauseButtonText = "▶ Resume Uploads";
            }
            else
            {
                _cloudPauseGate.Resume();
                CloudPauseButtonText = "⏸ Pause Uploads";
            }
        }

        [RelayCommand]
        private void RetryCloudItem(CloudUploadItem? item)
        {
            if (item == null) return;
            item.ErrorMessage = string.Empty;
            item.BytesUploaded = 0;
            item.ProgressPercent = 0;
            item.Status = CloudUploadStatus.Queued;
            PersistCloudQueue();
            UpdateCloudQueueStats();
        }

        [RelayCommand]
        private void RetryAllFailedCloud()
        {
            foreach (var item in CloudUploadQueue.Where(i => i.CanRetry).ToList())
            {
                item.ErrorMessage = string.Empty;
                item.BytesUploaded = 0;
                item.ProgressPercent = 0;
                item.Status = CloudUploadStatus.Queued;
            }
            PersistCloudQueue();
            UpdateCloudQueueStats();
        }

        [RelayCommand]
        private void ClearCompletedCloud()
        {
            var done = CloudUploadQueue.Where(i => i.Status == CloudUploadStatus.Completed).ToList();
            lock (_cloudQueueLock)
            {
                foreach (var d in done) CloudUploadQueue.Remove(d);
            }
            PersistCloudQueue();
            UpdateCloudQueueStats();
        }

        [RelayCommand]
        private void CancelAllCloudUploads()
        {
            int count = 0;
            try { _cloudActiveCts?.Cancel(); } catch { }
            lock (_cloudQueueLock)
            {
                foreach (var item in CloudUploadQueue.Where(i => i.Status is CloudUploadStatus.Queued or CloudUploadStatus.Uploading or CloudUploadStatus.Paused).ToList())
                {
                    item.Status = CloudUploadStatus.Cancelled;
                    item.SpeedMBps = 0;
                    item.ErrorMessage = "Cancelled (queue cleared)";
                    count++;
                }
            }
            PersistCloudQueue();
            UpdateCloudQueueStats();
            ShowGlobalStatus(count > 0
                ? $"Cancelled entire Cloud Delivery queue ({count} upload(s) aborted)."
                : "Cloud Delivery queue has no active or pending uploads.");
        }

        [RelayCommand]
        private async Task RemoveCloudItemAsync(CloudUploadItem? item)
        {
            if (item == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                "Remove queued upload?",
                $"Remove '{item.FileName}' from the Cloud Delivery queue?",
                "Remove");
            if (!ok) return;

            if (item.Status == CloudUploadStatus.Uploading) _cloudActiveCts?.Cancel();
            lock (_cloudQueueLock) { CloudUploadQueue.Remove(item); }
            PersistCloudQueue();
            UpdateCloudQueueStats();
        }

        private void PersistCloudQueue(bool synchronous = false)
        {
            List<CloudUploadItem> snapshot;
            lock (_cloudQueueLock) { snapshot = CloudUploadQueue.ToList(); }
            if (synchronous)
            {
                try { _stateManager.SaveCloudQueue(snapshot); } catch { }
            }
            else
            {
                _ = Task.Run(() => { try { _stateManager.SaveCloudQueue(snapshot); } catch { } });
            }
        }

        private void UpdateCloudQueueStats()
        {
            HasNoCloudQueueItems = CloudUploadQueue.Count == 0;
            int queued = CloudUploadQueue.Count(i => i.Status == CloudUploadStatus.Queued);
            int uploading = CloudUploadQueue.Count(i => i.Status == CloudUploadStatus.Uploading);
            int completed = CloudUploadQueue.Count(i => i.Status == CloudUploadStatus.Completed);
            int failed = CloudUploadQueue.Count(i => i.Status == CloudUploadStatus.Failed);

            string etaSegment = string.Empty;
            if (!IsCloudPaused && (uploading > 0 || queued > 0))
            {
                var activeItem = CloudUploadQueue.FirstOrDefault(i => i.Status == CloudUploadStatus.Uploading);
                double rateMBps = activeItem != null && activeItem.SpeedMBps > 0.05
                    ? activeItem.SpeedMBps
                    : (_cloudMaxSpeedMBps > 0.05 ? _cloudMaxSpeedMBps : 0);

                if (rateMBps > 0.05)
                {
                    long remainingBytes = CloudUploadQueue
                        .Where(i => i.Status is CloudUploadStatus.Uploading or CloudUploadStatus.Queued)
                        .Sum(i => Math.Max(0L, i.SizeBytes - i.BytesUploaded));
                    var totalEta = EtaEstimator.EstimateFromRate(remainingBytes, rateMBps * 1024.0 * 1024.0);
                    if (totalEta.HasValue)
                        etaSegment = $" • Queue {EtaEstimator.FormatEta(totalEta)}";
                }
            }

            CloudQueueSummary = $"{uploading} uploading • {queued} queued • {completed} delivered" +
                                (failed > 0 ? $" • {failed} failed" : string.Empty) +
                                etaSegment;
            NotifyWorkLockStateChanged();
        }

        private async Task ProcessCloudQueueAsync()
        {
            var lifetimeToken = _lifetimeCts.Token;
            while (!lifetimeToken.IsCancellationRequested)
            {
                try
                {
                CloudUploadItem? next = null;
                lock (_cloudQueueLock)
                {
                    next = CloudUploadQueue.LastOrDefault(i => i.Status == CloudUploadStatus.Queued);
                }

                if (next == null)
                {
                    await Task.Delay(700, lifetimeToken);
                    continue;
                }

                var target = _allCloudTargets.FirstOrDefault(t => t.TargetId == next.TargetId);
                if (target == null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        next.Status = CloudUploadStatus.Failed;
                        next.ErrorMessage = "Cloud target was deleted.";
                        UpdateCloudQueueStats();
                    });
                    PersistCloudQueue();
                    continue;
                }

                using var cts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
                _cloudActiveCts = cts;

                Dispatcher.UIThread.Post(() =>
                {
                    next.Status = CloudUploadStatus.Uploading;
                    next.ErrorMessage = string.Empty;
                    UpdateCloudQueueStats();
                });

                var prog = new Progress<CloudProgressUpdate>(u =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        next.BytesUploaded = u.BytesUploaded;
                        next.ProgressPercent = u.Percentage;
                        next.SpeedMBps = u.SpeedMBps;
                    });
                });

                try
                {
                    await _cloudEngine.UploadItemAsync(
                        next,
                        target,
                        () => _cloudMaxSpeedMBps,
                        prog,
                        cts.Token,
                        _cloudPauseGate);

                    Dispatcher.UIThread.Post(() =>
                    {
                        next.BytesUploaded = next.SizeBytes;
                        next.ProgressPercent = 100;
                        next.Status = CloudUploadStatus.Completed;
                        next.CompletedUtc = DateTime.UtcNow;
                        UpdateCloudQueueStats();
                    });
                }
                catch (OperationCanceledException)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        next.Status = CloudUploadStatus.Cancelled;
                        UpdateCloudQueueStats();
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        next.Status = CloudUploadStatus.Failed;
                        next.ErrorMessage = ex.Message;
                        UpdateCloudQueueStats();
                    });
                }
                finally
                {
                    _cloudActiveCts = null;
                    PersistCloudQueue();
                }
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception loopEx)
                {
                    Console.WriteLine($"[Cloud Supervisor] Recovered from unexpected error: {loopEx.Message}");
                    try { await Task.Delay(1000, lifetimeToken); } catch { break; }
                }
            }
        }
    }
}
