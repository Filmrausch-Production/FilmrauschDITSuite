using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Hardware;
using FilmrauschDITSuite.IO;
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
        private readonly SafeEjector _safeEjector = new();
        private readonly MultiFolderSyncEngine _multiSyncEngine = new();
        private readonly SimultaneousOffloadEngine _offloadEngine = new();
        private readonly DailyReportExporter _reportExporter = new();
        private readonly AsyncPauseGate _pauseGate = new();
        private readonly System.Timers.Timer _dateRolloverTimer;

        private string? _editingProfileId;
        private string? _editingProjectId;
        private DitProject? _previousActiveProject;
        private bool _suppressShootDaySave;

        public event Action? RequestOpenSettings;
        public event Action? RequestOpenProjectEditor;

        // --- PROJECTS & AUTO-INCREMENTING SHOOT DAY ---
        [ObservableProperty] private ObservableCollection<DitProject> _projects = new();
        [ObservableProperty] private DitProject? _activeProject;
        [ObservableProperty] private decimal? _activeShootDayNumber = 1;
        [ObservableProperty] private string _operatorName = string.Empty;

        [ObservableProperty] private string _shootDayRolloverNotice = string.Empty;
        [ObservableProperty] private bool _hasShootDayRolloverNotice = false;
        private int? _rolloverPreviousDay;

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

        // --- DRY-RUN PREVIEW STATE ---
        [ObservableProperty] private MultiSyncPlan? _activeDryRunPlan;
        [ObservableProperty] private SyncProfile? _activeDryRunProfile;
        [ObservableProperty] private bool _isAnalyzingDryRun = false;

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
        [ObservableProperty] private string _currentJobData = "0 B / 0 B";

        [ObservableProperty] private string _currentActionText = "Preparing...";
        [ObservableProperty] private string _currentActiveFile = "";

        [ObservableProperty] private bool _isTransferPaused = false;
        [ObservableProperty] private string _pauseButtonText = "⏸ Pause";
        private System.Threading.CancellationTokenSource? _activeTransferCts;

        // --- GLOBAL SETTINGS MODAL PROPERTIES ---
        [ObservableProperty] private string _settingsOperatorName = string.Empty;
        [ObservableProperty] private bool _settingsKeepWatchdogsOnSwitch = true;
        [ObservableProperty] private bool _settingsEnableAudioChimes = true;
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
        [ObservableProperty] private bool _reportIncludeGlobalRuns = true;
        [ObservableProperty] private bool _reportIncludeFileDetails = true;
        [ObservableProperty] private bool _reportIncludeFourFrameStrips = true;
        [ObservableProperty] private bool _isExportingReport = false;
        [ObservableProperty] private bool _hasNoTransferHistory = true;
        [ObservableProperty] private string _reportsStatusMessage = string.Empty;
        [ObservableProperty] private bool _hasReportsStatusMessage = false;
        [ObservableProperty] private string _reportsSummaryStats = "0 transfers • 0 B";
        [ObservableProperty] private TransferRecord? _selectedHistoryRecord;
        [ObservableProperty] private bool _hasSelectedHistoryRecord = false;

        // --- OFFLOAD MEDIA TAB (1 -> N SIMULTANEOUS INGEST) ---
        [ObservableProperty] private string _offloadSourcePath = string.Empty;
        [ObservableProperty] private bool _hasOffloadSource = false;
        [ObservableProperty] private ObservableCollection<string> _offloadDestinationRoots = new();
        [ObservableProperty] private ObservableCollection<OffloadDestinationCheck> _offloadDestinationChecks = new();
        [ObservableProperty] private string _offloadCameraLabel = "CamA";
        [ObservableProperty] private string _offloadRollLabel = "A001";
        [ObservableProperty] private string _offloadFolderTemplate = "{Project}/{ShootDay}/{Cam}_{Roll}";
        [ObservableProperty] private string _offloadResolvedPreview = "Untitled_Production\\Day01\\CamA_A001";
        [ObservableProperty] private string _offloadVerificationMode = "xxHash3-64 (Next-Gen Ultra-Fast)";
        [ObservableProperty] private bool _offloadAutoEjectSource = false;
        [ObservableProperty] private bool _offloadDoubleVerifySource = false;
        [ObservableProperty] private bool _offloadSkipExistingVerified = true;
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

        public MainWindowViewModel()
        {
            _pipelineManager = new PipelineManager();
            _volumeManager = new VolumeManager();
            _stateManager = new StateManager();
            _watchdogManager = new WatchdogManager();

            LoadGlobalSettingsAndProjects();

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
                            ActiveDryRunProfile = profile;
                            ActiveDryRunPlan = plan;
                            NavigateTo("Profiles");
                            ShowProfilesSubView("DryRun");
                            ShowProfilesBanner($"Offline folder connected for '{profile.Name}' — review changes below and confirm to start sync.");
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
                        ShowProfilesBanner($"Watchdog settled — running Smart Mirror sync for '{profile.Name}'...");
                        SyncNow(profile);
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
            RemapSavedProfilesToActiveVolumes();
            RebuildFilteredProfileLists();
            ReloadTransferHistory();
            UpdateOffloadPreview();
            Task.Run(ProcessPipelineAsync);
        }

        // --- PROJECT LOADING, SWITCHING & AUTO-INCREMENTING SHOOT DAY ---

        private void LoadGlobalSettingsAndProjects()
        {
            var settings = _stateManager.LoadSettings();
            OperatorName = settings.OperatorName ?? string.Empty;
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
            foreach (var p in loadedProjects) Projects.Add(p);

            var initial = Projects.FirstOrDefault(p => string.Equals(p.ProjectId, settings.ActiveProjectId, StringComparison.OrdinalIgnoreCase))
                          ?? Projects[0];

            ActiveProject = initial;
        }

        partial void OnActiveProjectChanged(DitProject? value)
        {
            if (value == null) return;

            var oldProject = _previousActiveProject;
            if (oldProject != null && !string.Equals(oldProject.ProjectId, value.ProjectId, StringComparison.OrdinalIgnoreCase))
            {
                ApplyProjectSwitchWatchdogPolicy(oldProject);
            }

            _previousActiveProject = value;
            value.LastOpenedUtc = DateTime.UtcNow;

            var settings = _stateManager.LoadSettings();
            settings.ActiveProjectId = value.ProjectId;
            settings.ActiveProjectName = value.Name;
            settings.ActiveShootDay = value.ShootDayDisplay;
            _stateManager.SaveSettings(settings);

            _suppressShootDaySave = true;
            try
            {
                ActiveShootDayNumber = value.ShootDayNumber;
            }
            finally
            {
                _suppressShootDaySave = false;
            }

            CheckActiveProjectDateRollover();
            RebuildFilteredProfileLists();
            RebuildOffloadPresetsList();
            ReloadTransferHistory();
            UpdateOffloadPreview();
        }

        partial void OnActiveShootDayNumberChanged(decimal? value)
        {
            if (_suppressShootDaySave || ActiveProject == null || value == null) return;

            int newDay = Math.Max(1, (int)Math.Round(value.Value));
            if (ActiveProject.ShootDayNumber != newDay)
            {
                if (!ActiveProject.ShootDayDates.ContainsKey(newDay))
                {
                    ActiveProject.SetDateForShootDay(newDay, DateTime.Now.ToString("yyyy-MM-dd"));
                }
                ActiveProject.ShootDayNumber = newDay;
                _stateManager.SaveProjects(Projects.ToList());

                var settings = _stateManager.LoadSettings();
                settings.ActiveShootDay = ActiveProject.ShootDayWithDateDisplay;
                _stateManager.SaveSettings(settings);
                ReloadTransferHistory();
                UpdateOffloadPreview();
            }
        }

        private void CheckActiveProjectDateRollover()
        {
            if (ActiveProject == null) return;

            var today = DateOnly.FromDateTime(DateTime.Now);
            if (ActiveProject.CheckAndAutoIncrementShootDay(today, out int prevDay, out string prevDate))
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

                _stateManager.SaveProjects(Projects.ToList());

                var settings = _stateManager.LoadSettings();
                settings.ActiveShootDay = ActiveProject.ShootDayDisplay;
                _stateManager.SaveSettings(settings);

                ShootDayRolloverNotice = $"New calendar day detected ({today:yyyy-MM-dd}) — Shooting Day for '{ActiveProject.Name}' automatically incremented from Day {prevDay:D2} ({prevDate}) to {ActiveProject.ShootDayDisplay}.";
                HasShootDayRolloverNotice = true;
                ReloadTransferHistory();
            }
        }

        [RelayCommand]
        private void IncrementShootDay()
        {
            if (ActiveProject == null) return;
            ActiveShootDayNumber = Math.Min(999, (ActiveShootDayNumber ?? 1) + 1);
        }

        [RelayCommand]
        private void DecrementShootDay()
        {
            if (ActiveProject == null) return;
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
            if (ActiveProject != null && _rolloverPreviousDay.HasValue)
            {
                ActiveProject.ShootDayNumber = _rolloverPreviousDay.Value;
                ActiveProject.LastShootDateIso = DateTime.Now.ToString("yyyy-MM-dd");
                _suppressShootDaySave = true;
                try { ActiveShootDayNumber = ActiveProject.ShootDayNumber; }
                finally { _suppressShootDaySave = false; }

                _stateManager.SaveProjects(Projects.ToList());
                ReloadTransferHistory();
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
            EditProjectCustomIgnores = string.Empty;
            EditProjectExcludeModeOption = ProjectExcludeModeOptions[0];
            EditProjectWatchdogPolicyOption = ProjectWatchdogPolicyOptions[0];

            RequestOpenProjectEditor?.Invoke();
        }

        [RelayCommand]
        private void EditActiveProject()
        {
            if (ActiveProject == null) return;

            _editingProjectId = ActiveProject.ProjectId;
            ProjectEditorTitle = $"PROJECT SETTINGS — {ActiveProject.Name}";
            CanDeleteEditingProject = Projects.Count > 1;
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

            if (!string.IsNullOrEmpty(_editingProjectId))
            {
                var existing = Projects.FirstOrDefault(p => p.ProjectId == _editingProjectId);
                if (existing != null)
                {
                    existing.Name = name;
                    existing.ShootDayNumber = dayNum;
                    existing.SetDateForShootDay(dayNum, string.IsNullOrWhiteSpace(EditProjectShootDayDateIso) ? DateTime.Now.ToString("yyyy-MM-dd") : EditProjectShootDayDateIso);
                    existing.ProductionCompany = EditProjectProduction?.Trim() ?? string.Empty;
                    existing.Client = EditProjectClient?.Trim() ?? string.Empty;
                    existing.Director = EditProjectDirector?.Trim() ?? string.Empty;
                    existing.Cinematographer = EditProjectDop?.Trim() ?? string.Empty;
                    existing.DitOperator = EditProjectOperator?.Trim() ?? string.Empty;
                    existing.CustomLogoPath = EditProjectLogoPath?.Trim() ?? string.Empty;
                    existing.Notes = EditProjectNotes?.Trim() ?? string.Empty;
                    existing.ExcludeMode = excludeMode;
                    existing.CustomIgnores = EditProjectCustomIgnores?.Trim() ?? string.Empty;
                    existing.WatchdogPolicy = policy;

                    _stateManager.SaveProjects(Projects.ToList());

                    _suppressShootDaySave = true;
                    try { ActiveShootDayNumber = existing.ShootDayNumber; }
                    finally { _suppressShootDaySave = false; }

                    ReloadTransferHistory();
                    ShowProfilesBanner($"Saved project '{existing.Name}' ({existing.ShootDayDisplay}).");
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
                ExcludeMode = excludeMode,
                CustomIgnores = EditProjectCustomIgnores?.Trim() ?? string.Empty,
                WatchdogPolicy = policy
            };

            Projects.Add(created);
            _stateManager.SaveProjects(Projects.ToList());
            ActiveProject = created;
            ShowProfilesBanner($"Created and switched to project '{created.Name}'.");
            return true;
        }

        public bool TryDeleteEditingProject()
        {
            if (string.IsNullOrEmpty(_editingProjectId) || Projects.Count <= 1)
                return false;

            var target = Projects.FirstOrDefault(p => p.ProjectId == _editingProjectId);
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
            _stateManager.SaveProjects(Projects.ToList());
            ActiveProject = Projects[0];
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
            IsOffloadViewVisible = (page == "Offload");
            IsProfilesViewVisible = (page == "Profiles");
            IsReportsViewVisible = (page == "Reports");
            IsCloudViewVisible = (page == "Cloud");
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
            SettingsEnableAudioChimes = settings.EnableAudioChimes;
            SettingsDefaultHashAlgo = MatchVerificationOption(settings.DefaultHashAlgo);
            SettingsHashRetries = string.IsNullOrWhiteSpace(settings.HashRetries) ? "3" : settings.HashRetries;
            SettingsBitrateThreshold = string.IsNullOrWhiteSpace(settings.BitrateThreshold) ? "12" : settings.BitrateThreshold;
            SettingsGlobalIgnores = settings.GlobalIgnores;
            SettingsHeavyExts = settings.HeavyExts;

            RequestOpenSettings?.Invoke();
        }

        [RelayCommand]
        private void SaveAppSettings()
        {
            var settings = _stateManager.LoadSettings();
            settings.OperatorName = SettingsOperatorName?.Trim() ?? string.Empty;
            settings.KeepProjectWatchdogsActiveOnSwitch = SettingsKeepWatchdogsOnSwitch;
            settings.EnableAudioChimes = SettingsEnableAudioChimes;
            settings.DefaultHashAlgo = SettingsDefaultHashAlgo;
            settings.HashRetries = int.TryParse(SettingsHashRetries, out int r) && r > 0 ? Math.Min(r, 10).ToString() : "3";
            settings.BitrateThreshold = double.TryParse(SettingsBitrateThreshold?.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double mbps) && mbps >= 1
                ? Math.Min(mbps, 500).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
                : "12";
            settings.GlobalIgnores = SettingsGlobalIgnores?.Trim() ?? string.Empty;
            settings.HeavyExts = SettingsHeavyExts?.Trim() ?? string.Empty;

            _stateManager.SaveSettings(settings);
            OperatorName = settings.OperatorName;
            ShowProfilesBanner("Saved global suite settings.");
        }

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

        private void RefreshHardwareStatus()
        {
            var activeDrives = _volumeManager.GetActiveDrives();
            HardwareStatus = $"HARDWARE BAY ({activeDrives.Count})";

            ActiveVolumes.Clear();
            foreach (var drive in activeDrives)
            {
                drive.IsBusyInTransfer = _pipelineManager.IsDriveRootInUse(drive.LastKnownLetter);
                ActiveVolumes.Add(drive);
            }

            UpdateVolumeProjectHighlightsAndGrouping();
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
                drive.IsBusyInTransfer = _pipelineManager.IsDriveRootInUse(drive.LastKnownLetter);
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
            foreach (var p in profiles)
            {
                int before = p.PeerFolders.Count;
                p.EnsurePeersMigrated();
                if (before == 0 && p.PeerFolders.Count > 0) migrated = true;
                p.IsWatchdogActive = _watchdogManager.IsWatching(p.SyncID);
                p.RefreshComputedStatuses();
                _allSyncProfiles.Add(p);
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
            string? activeId = ActiveProject?.ProjectId;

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
        private void RemovePeerFolder(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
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

            string? assignedProjectId = SelectedEditorScopeOption == EditorScopeOptions[1]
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
                ActiveDryRunProfile = profile;
                ActiveDryRunPlan = plan;
                ShowProfilesSubView("DryRun");
                ShowProfilesBanner($"Dry-run ready for '{profile.Name}'.");
            }
            finally
            {
                IsAnalyzingDryRun = false;
            }
        }

        [RelayCommand]
        private void CloseDryRunPreview()
        {
            ActiveDryRunPlan = null;
            ActiveDryRunProfile = null;
            ShowProfilesSubView("List");
        }

        [RelayCommand]
        private void ExecuteApprovedDryRun()
        {
            if (ActiveDryRunProfile == null || ActiveDryRunPlan == null || !ActiveDryRunPlan.CanExecute)
                return;

            EnqueueMultiFolderSync(ActiveDryRunProfile, ActiveDryRunPlan);
            CloseDryRunPreview();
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

            int onlineCount = profile.PeerFolders.Count(Directory.Exists);
            ShowProfilesBanner(isNowWatching
                ? $"Watchdog ON for '{profile.Name}' ({onlineCount}/{profile.PeerFolders.Count} online — auto-checks when offline folders connect)."
                : $"Watchdog OFF for '{profile.Name}'.");
        }

        [RelayCommand]
        private void DeleteProfile(SyncProfile? profile)
        {
            if (profile == null) return;

            _watchdogManager.StopWatchdog(profile.SyncID);
            profile.IsWatchdogActive = false;

            _allSyncProfiles.Remove(profile);
            _stateManager.SaveSyncProfiles(_allSyncProfiles);
            RebuildFilteredProfileLists();
            ShowProfilesBanner($"Deleted profile '{profile.Name}'.");
        }

        [RelayCommand]
        private void SyncNow(SyncProfile? profile)
        {
            if (profile == null) return;
            EnqueueMultiFolderSync(profile, precomputedPlan: null);
        }

        private void EnqueueMultiFolderSync(SyncProfile profile, MultiSyncPlan? precomputedPlan)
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
                Status = SyncJobStatus.Queued
            };

            _pipelineManager.Enqueue(job);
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

        private async Task ProcessPipelineAsync()
        {
            var syncController = new MasterSyncController();

            var progress = new Progress<JobProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsTransferPaused)
                    {
                        CurrentJobProgress = p.Percentage;
                        CurrentJobSpeed = p.FormattedSpeedAndEta;
                        CurrentJobData = p.FormattedData;
                        CurrentActiveFile = p.CurrentFileName;
                        CurrentActionText = p.CurrentAction;
                    }
                });
            });

            while (true)
            {
                var job = _pipelineManager.GetNextJob();
                if (job != null)
                {
                    _pauseGate.Resume();

                    Dispatcher.UIThread.Post(() =>
                    {
                        CurrentJob = job;
                        CurrentJobProgress = 0;
                        CurrentJobSpeed = "Calculating...";
                        CurrentJobData = "Comparing folder trees...";
                        CurrentActionText = "Analyzing deltas:";
                        CurrentActiveFile = job.Name;
                        IsTransferPaused = false;
                        PauseButtonText = "⏸ Pause";
                        UpdateVolumeBusyLocks();
                    });

                    var cts = new System.Threading.CancellationTokenSource();
                    _activeTransferCts = cts;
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
                        }
                        else if (job.MultiPeerProfile != null)
                        {
                            bool ok = await _multiSyncEngine.ExecuteSyncPlanAsync(
                                job.MultiPeerProfile,
                                job.PrecomputedPlan,
                                progress,
                                cts.Token,
                                _pauseGate,
                                auditRecord);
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
                        _activeTransferCts = null;
                        cts.Dispose();

                        if (job.Status == SyncJobStatus.Hardware_Wait)
                        {
                            _pipelineManager.MarkCurrentJobHardwareWait();
                            Dispatcher.UIThread.Post(() =>
                                ShowHardwareBanner($"Drive disconnected during '{job.Name}' — waiting for reconnect..."));
                        }
                        else
                        {
                            try { _stateManager.SaveTransferRecord(auditRecord); } catch { }
                            _pipelineManager.ClearCurrentJob();

                            bool chimesOn = _stateManager.LoadSettings().EnableAudioChimes;
                            if (job.Status == SyncJobStatus.Completed)
                            {
                                AudioChimeService.PlaySuccessChime(chimesOn);

                                // Auto-increment roll label & optionally auto-eject source camera card after verified offload!
                                if (job.OffloadRequest != null)
                                {
                                    var req = job.OffloadRequest;
                                    string nextRoll = OffloadTokenResolver.IncrementRollLabel(req.RollLabel);
                                    Dispatcher.UIThread.Post(() =>
                                    {
                                        OffloadRollLabel = nextRoll;
                                        ShowGlobalStatus($"Verified offload complete: '{job.Name}' — next roll ready ({nextRoll}).");
                                    });

                                    if (req.AutoEjectSource)
                                    {
                                        string? srcRoot = Path.GetPathRoot(req.SourcePath);
                                        if (!string.IsNullOrEmpty(srcRoot))
                                        {
                                            var ejectRes = _safeEjector.EjectVolume(srcRoot);
                                            Dispatcher.UIThread.Post(() =>
                                            {
                                                ShowGlobalStatus($"Offload verified • Auto-Eject {srcRoot}: {ejectRes.Message}");
                                                RefreshHardwareStatus();
                                            });
                                        }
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
                        CurrentJob = null;
                        CurrentJobProgress = 0;
                        CurrentJobSpeed = "0 MB/s";
                        CurrentJobData = "0 B / 0 B";
                        CurrentActionText = "";
                        CurrentActiveFile = "";
                        RefreshPipelineUI();
                        UpdateVolumeBusyLocks();
                        ReloadTransferHistory();
                    });
                }
                else
                {
                    await Task.Delay(500);
                }
            }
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
        partial void OnReportIncludeGlobalRunsChanged(bool value) => ReloadTransferHistory();
        partial void OnSelectedHistoryRecordChanged(TransferRecord? value) => HasSelectedHistoryRecord = value != null;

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
        private void ReloadTransferHistory()
        {
            var all = _stateManager.LoadTransferRecords(projectId: null);
            string? activeId = ActiveProject?.ProjectId;

            _allTransferRecords.Clear();
            foreach (var rec in all)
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
            _stateManager.SaveTransferRecord(record);
            ReloadTransferHistory();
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
                _stateManager.SaveTransferRecord(rec);
            }

            ReloadTransferHistory();
            ShowReportsBanner(moveToArchive
                ? $"Archived {selected.Count} selected transfer(s)."
                : $"Restored {selected.Count} selected transfer(s) to Active.");
        }

        [RelayCommand]
        private void DeleteHistoryRecord(TransferRecord? record)
        {
            if (record == null) return;
            if (_stateManager.DeleteTransferRecord(record.RecordId))
            {
                ReloadTransferHistory();
                ShowReportsBanner($"Removed transfer log '{record.JobName}' from history.");
            }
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
                    IncludeFourFrameStrips = ReportIncludeFourFrameStrips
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

        partial void OnOffloadCameraLabelChanged(string value) => UpdateOffloadPreview();
        partial void OnOffloadRollLabelChanged(string value) => UpdateOffloadPreview();
        partial void OnOffloadFolderTemplateChanged(string value) => UpdateOffloadPreview();
        partial void OnSelectedOffloadPresetChanged(OffloadPreset? value)
        {
            if (value != null) ApplyOffloadPreset(value);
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
                ? "{Project}/{ShootDay}/{Cam}_{Roll}"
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
        private void DeleteSelectedOffloadPreset()
        {
            if (SelectedOffloadPreset == null) return;
            string name = SelectedOffloadPreset.Name;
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
        private void RemoveOffloadDestination(string? rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return;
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

            return new OffloadRequest
            {
                SourcePath = OffloadSourcePath,
                SourceVolumeSerial = _volumeManager.GetSerialForPath(OffloadSourcePath),
                DestinationRoots = OffloadDestinationRoots.ToList(),
                FolderTokenTemplate = OffloadFolderTemplate,
                CameraLabel = string.IsNullOrWhiteSpace(OffloadCameraLabel) ? "CamA" : OffloadCameraLabel.Trim(),
                RollLabel = string.IsNullOrWhiteSpace(OffloadRollLabel) ? "A001" : OffloadRollLabel.Trim(),
                VerificationMode = OffloadVerificationMode,
                AutoEjectSource = OffloadAutoEjectSource,
                DoubleVerifySource = OffloadDoubleVerifySource,
                SkipExistingVerified = OffloadSkipExistingVerified,
                HashRetries = retries,
                ProjectId = ActiveProject?.ProjectId ?? string.Empty,
                ProjectName = ActiveProject?.Name ?? "Untitled Production",
                ShootDayNumber = ActiveProject?.ShootDayNumber ?? 1,
                ShootDayDisplay = ActiveProject?.ShootDayDisplay ?? "Day 01",
                ShootDateIso = ActiveProject?.ActiveShootDayDateIso ?? DateTime.Now.ToString("yyyy-MM-dd"),
                OperatorName = !string.IsNullOrWhiteSpace(ActiveProject?.DitOperator) ? ActiveProject.DitOperator : OperatorName
            };
        }

        private void UpdateOffloadPreview()
        {
            var req = BuildCurrentOffloadRequest();
            OffloadResolvedPreview = OffloadTokenResolver.ResolveRelativePath(req);
        }

        [RelayCommand]
        private async Task RunOffloadPreFlightAsync()
        {
            if (IsRunningOffloadPreFlight) return;
            IsRunningOffloadPreFlight = true;
            UpdateOffloadPreview();

            try
            {
                var req = BuildCurrentOffloadRequest();
                var result = await Task.Run(() => _offloadEngine.RunPreFlight(req));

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
            }
            finally
            {
                IsRunningOffloadPreFlight = false;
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

            var req = BuildCurrentOffloadRequest();
            HasActiveTransfer = true;

            var job = new SyncJob
            {
                Name = $"Offload {req.CameraLabel}_{req.RollLabel} (1→{req.DestinationRoots.Count})",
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
            ShowGlobalStatus($"Queued 1→{req.DestinationRoots.Count} Simultaneous Offload: {req.CameraLabel}_{req.RollLabel} ({OffloadSourceSummary}).");
        }

        public void Dispose()
        {
            _dateRolloverTimer.Stop();
            _dateRolloverTimer.Dispose();
            _activeTransferCts?.Cancel();
            _watchdogManager.Dispose();
        }
    }
}
