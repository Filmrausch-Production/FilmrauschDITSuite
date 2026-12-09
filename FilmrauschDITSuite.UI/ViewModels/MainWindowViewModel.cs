using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Hardware;
using FilmrauschDITSuite.IO;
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
        private readonly AsyncPauseGate _pauseGate = new();
        private string? _editingProfileId;
        private bool _suppressContextAutoSave;

        public event Action? RequestOpenProfileBuilder;
        public event Action? RequestOpenSettings;

        // --- PRODUCTION CONTEXT (TOP BAR) ---
        [ObservableProperty] private string _activeProjectName = "Untitled Production";
        [ObservableProperty] private string _activeShootDay = "Day 01";
        [ObservableProperty] private string _operatorName = string.Empty;

        // --- HARDWARE BAY ---
        [ObservableProperty] private string _hardwareStatus = "Scanning for drives...";
        [ObservableProperty] private string _hardwareBannerMessage = string.Empty;
        [ObservableProperty] private bool _hasHardwareBannerMessage = false;
        [ObservableProperty] private ObservableCollection<VolumeEntity> _activeVolumes = new();

        // --- 4-TAB NAVIGATION STATE ---
        [ObservableProperty] private bool _isOffloadViewVisible = false;
        [ObservableProperty] private bool _isProfilesViewVisible = true;
        [ObservableProperty] private bool _isReportsViewVisible = false;
        [ObservableProperty] private bool _isCloudViewVisible = false;

        // --- SAVED PROFILES & STATUS BANNER ---
        [ObservableProperty] private ObservableCollection<SyncProfile> _savedProfiles = new();
        [ObservableProperty] private string _profilesStatusMessage = string.Empty;
        [ObservableProperty] private bool _hasProfilesStatusMessage = false;

        // --- SMART FOOTER (PIPELINE & ACTIVE TRANSFER) ---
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

        // --- PROFILE BUILDER PROPERTIES ---
        [ObservableProperty] private string _profileBuilderTitle = "NEW SYNC PROFILE";
        [ObservableProperty] private string _profileBuilderSaveText = "Save Sync Profile";
        [ObservableProperty] private string _profileValidationError = string.Empty;
        [ObservableProperty] private bool _hasProfileValidationError = false;

        [ObservableProperty] private string _profileName = "New Camera Offload";
        [ObservableProperty] private string _sourceFolderPath = string.Empty;
        [ObservableProperty] private ObservableCollection<string> _destinationPaths = new();
        [ObservableProperty]
        private List<string> _verificationModes = new()
        {
            "xxHash64 (Ultra-Fast Camera Standard)",
            "SHA1 (Fast & Secure)",
            "MD5 (Legacy)",
            "None (Fast Copy)"
        };
        [ObservableProperty] private string _selectedVerificationMode = "xxHash64 (Ultra-Fast Camera Standard)";
        [ObservableProperty]
        private List<string> _proxyModes = new()
        {
            "Standard (Sync Everything)",
            "Proxies Only",
            "Exclude Heavy RAW"
        };
        [ObservableProperty] private string _selectedProxyMode = "Standard (Sync Everything)";
        [ObservableProperty] private string _customIgnorePatterns = string.Empty;

        // --- GLOBAL SETTINGS MODAL PROPERTIES ---
        [ObservableProperty] private string _settingsProjectName = "Untitled Production";
        [ObservableProperty] private string _settingsShootDay = "Day 01";
        [ObservableProperty] private string _settingsOperatorName = string.Empty;
        [ObservableProperty] private string _settingsDefaultHashAlgo = "xxHash64 (Ultra-Fast Camera Standard)";
        [ObservableProperty] private string _settingsHashRetries = "3";
        [ObservableProperty] private string _settingsGlobalIgnores = string.Empty;
        [ObservableProperty] private string _settingsHeavyExts = string.Empty;

        public MainWindowViewModel()
        {
            _pipelineManager = new PipelineManager();
            _volumeManager = new VolumeManager();
            _stateManager = new StateManager();
            _watchdogManager = new WatchdogManager();

            LoadAppSettingsIntoContext();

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

            _watchdogManager.OnAutoSyncTriggered += profileId =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var profile = SavedProfiles.FirstOrDefault(p => p.SyncID == profileId);
                    if (profile != null)
                    {
                        ShowProfilesBanner($"Watchdog change settled — auto-syncing '{profile.Name}'...");
                        SyncNow(profile);
                    }
                });
            };

            RefreshHardwareStatus();
            LoadSavedProfiles();
            RemapSavedProfilesToActiveVolumes();
            Task.Run(ProcessPipelineAsync);
        }

        // --- PRODUCTION CONTEXT AUTO-SAVE ---
        partial void OnActiveProjectNameChanged(string value) => PersistProductionContext();
        partial void OnActiveShootDayChanged(string value) => PersistProductionContext();

        private void LoadAppSettingsIntoContext()
        {
            var settings = _stateManager.LoadSettings();
            _suppressContextAutoSave = true;
            try
            {
                ActiveProjectName = string.IsNullOrWhiteSpace(settings.ActiveProjectName) ? "Untitled Production" : settings.ActiveProjectName;
                ActiveShootDay = string.IsNullOrWhiteSpace(settings.ActiveShootDay) ? "Day 01" : settings.ActiveShootDay;
                OperatorName = settings.OperatorName ?? string.Empty;
                SelectedVerificationMode = MatchVerificationOption(settings.DefaultHashAlgo);
            }
            finally
            {
                _suppressContextAutoSave = false;
            }
        }

        private void PersistProductionContext()
        {
            if (_suppressContextAutoSave) return;
            var settings = _stateManager.LoadSettings();
            settings.ActiveProjectName = string.IsNullOrWhiteSpace(ActiveProjectName) ? "Untitled Production" : ActiveProjectName.Trim();
            settings.ActiveShootDay = string.IsNullOrWhiteSpace(ActiveShootDay) ? "Day 01" : ActiveShootDay.Trim();
            _stateManager.SaveSettings(settings);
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

        // --- SETTINGS MODAL COMMANDS ---
        [RelayCommand]
        private void OpenSettings()
        {
            var settings = _stateManager.LoadSettings();
            SettingsProjectName = ActiveProjectName;
            SettingsShootDay = ActiveShootDay;
            SettingsOperatorName = settings.OperatorName ?? string.Empty;
            SettingsDefaultHashAlgo = MatchVerificationOption(settings.DefaultHashAlgo);
            SettingsHashRetries = string.IsNullOrWhiteSpace(settings.HashRetries) ? "3" : settings.HashRetries;
            SettingsGlobalIgnores = settings.GlobalIgnores;
            SettingsHeavyExts = settings.HeavyExts;

            RequestOpenSettings?.Invoke();
        }

        [RelayCommand]
        private void SaveAppSettings()
        {
            var settings = _stateManager.LoadSettings();
            settings.ActiveProjectName = string.IsNullOrWhiteSpace(SettingsProjectName) ? "Untitled Production" : SettingsProjectName.Trim();
            settings.ActiveShootDay = string.IsNullOrWhiteSpace(SettingsShootDay) ? "Day 01" : SettingsShootDay.Trim();
            settings.OperatorName = SettingsOperatorName?.Trim() ?? string.Empty;
            settings.DefaultHashAlgo = SettingsDefaultHashAlgo;
            settings.HashRetries = int.TryParse(SettingsHashRetries, out int r) && r > 0 ? Math.Min(r, 10).ToString() : "3";
            settings.GlobalIgnores = SettingsGlobalIgnores?.Trim() ?? string.Empty;
            settings.HeavyExts = SettingsHeavyExts?.Trim() ?? string.Empty;

            _stateManager.SaveSettings(settings);
            LoadAppSettingsIntoContext();
            ShowProfilesBanner("Saved global suite settings.");
        }

        // --- HARDWARE BAY COMMANDS (NICKNAMES, SERIAL REMAP & SAFE EJECT) ---

        private void OnHardwareVolumesChanged()
        {
            RefreshHardwareStatus();
            RemapSavedProfilesToActiveVolumes();

            int resumed = _pipelineManager.ResumeHardwareWaitJobs(job =>
            {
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

            foreach (var p in SavedProfiles)
            {
                string resolvedSource = VolumeManager.RemapPathRoot(p.SourceFolder, p.SourceVolumeSerial, active);
                if (!string.Equals(resolvedSource, p.SourceFolder, StringComparison.OrdinalIgnoreCase))
                {
                    p.SourceFolder = resolvedSource;
                    anyRemapped = true;
                }

                bool destChanged = false;
                var updatedDests = new List<string>();
                var updatedSerialMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var dest in p.DestinationFolders)
                {
                    p.DestinationVolumeSerials.TryGetValue(dest, out string? serial);
                    string resolvedDest = VolumeManager.RemapPathRoot(dest, serial, active);
                    if (!string.Equals(resolvedDest, dest, StringComparison.OrdinalIgnoreCase))
                    {
                        destChanged = true;
                        anyRemapped = true;
                    }
                    updatedDests.Add(resolvedDest);
                    if (!string.IsNullOrWhiteSpace(serial))
                    {
                        updatedSerialMap[resolvedDest] = serial;
                    }
                }

                if (destChanged)
                {
                    p.DestinationFolders = updatedDests;
                    p.DestinationVolumeSerials = updatedSerialMap;
                    p.NotifyDestinationsChanged();
                }
            }

            if (anyRemapped)
            {
                _stateManager.SaveSyncProfiles(SavedProfiles.ToList());
                ShowProfilesBanner("Remapped profile paths automatically via hardware drive serials.");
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
            ShowHardwareBanner($"Saved label for {volume.LastKnownLetter}");
        }

        [RelayCommand]
        private async Task EjectVolumeAsync(VolumeEntity? volume)
        {
            if (volume == null) return;

            if (volume.IsSystemDrive)
            {
                ShowHardwareBanner("System boot drive cannot be ejected.");
                return;
            }

            if (_pipelineManager.IsDriveRootInUse(volume.LastKnownLetter))
            {
                ShowHardwareBanner($"{volume.LastKnownLetter} is locked by an active transfer.");
                return;
            }

            // Stop any active Watchdogs pointing to this drive before locking the volume
            string normRoot = volume.LastKnownLetter.TrimEnd('\\') + "\\";
            foreach (var p in SavedProfiles.Where(p => p.IsWatchdogActive && p.SourceFolder.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase)))
            {
                _watchdogManager.StopWatchdog(p.SyncID);
                p.IsWatchdogActive = false;
            }

            ShowHardwareBanner($"Flushing caches & dismounting {volume.LastKnownLetter}...");
            string letter = volume.LastKnownLetter;

            bool ejected = await Task.Run(() => _safeEjector.DismountVolume(letter));
            if (ejected)
            {
                ShowHardwareBanner($"Safely dismounted {letter} — safe to unplug.");
                RefreshHardwareStatus();
            }
            else
            {
                ShowHardwareBanner($"Could not lock {letter} (close open files or run as Admin for fixed drives).");
            }
        }

        // --- PROFILE MANAGEMENT COMMANDS ---
        private void LoadSavedProfiles()
        {
            var profiles = _stateManager.LoadSyncProfiles();
            SavedProfiles.Clear();
            foreach (var p in profiles)
            {
                p.IsWatchdogActive = _watchdogManager.IsWatching(p.SyncID);
                SavedProfiles.Add(p);
            }
        }

        [RelayCommand]
        private void StartNewProfile()
        {
            ResetProfileBuilderForm();
            RequestOpenProfileBuilder?.Invoke();
        }

        [RelayCommand]
        private void EditProfile(SyncProfile? profile)
        {
            if (profile == null) return;

            _editingProfileId = profile.SyncID;
            ProfileBuilderTitle = "EDIT SYNC PROFILE";
            ProfileBuilderSaveText = "Save Changes";
            ClearBuilderValidation();

            ProfileName = profile.Name;
            SourceFolderPath = profile.SourceFolder;
            DestinationPaths.Clear();
            foreach (var dest in profile.DestinationFolders)
            {
                DestinationPaths.Add(dest);
            }

            SelectedVerificationMode = MatchVerificationOption(profile.VerificationMode);
            SelectedProxyMode = MatchProxyOption(profile.ProxyMode);
            CustomIgnorePatterns = profile.Ignore ?? string.Empty;

            RequestOpenProfileBuilder?.Invoke();
        }

        [RelayCommand]
        private void ToggleWatchdog(SyncProfile? profile)
        {
            if (profile == null) return;

            if (!_watchdogManager.IsWatching(profile.SyncID) &&
                (string.IsNullOrWhiteSpace(profile.SourceFolder) || !Directory.Exists(profile.SourceFolder)))
            {
                profile.IsWatchdogActive = false;
                ShowProfilesBanner($"Cannot start Watchdog for '{profile.Name}': Source folder '{profile.SourceFolder}' is offline.");
                return;
            }

            var appSettings = _stateManager.LoadSettings();
            var ignores = ScannerOptions.ParseCsvList(appSettings.GlobalIgnores, profile.Ignore);

            bool isNowWatching = _watchdogManager.ToggleWatchdog(profile, ignores);
            profile.IsWatchdogActive = isNowWatching;

            ShowProfilesBanner(isNowWatching
                ? $"Watchdog ON for '{profile.Name}' — monitoring '{profile.SourceFolder}' (5s settle delay)."
                : $"Watchdog OFF for '{profile.Name}'.");
        }

        [RelayCommand]
        private void DeleteProfile(SyncProfile? profile)
        {
            if (profile == null) return;

            _watchdogManager.StopWatchdog(profile.SyncID);
            profile.IsWatchdogActive = false;

            SavedProfiles.Remove(profile);
            _stateManager.SaveSyncProfiles(SavedProfiles.ToList());
            ShowProfilesBanner($"Deleted profile '{profile.Name}'.");
        }

        [RelayCommand]
        private void SyncNow(SyncProfile? profile)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.SourceFolder) || profile.DestinationFolders.Count == 0)
                return;

            RemapSavedProfilesToActiveVolumes();

            if (!Directory.Exists(profile.SourceFolder))
            {
                ShowProfilesBanner($"Cannot sync '{profile.Name}': Source folder '{profile.SourceFolder}' is not accessible.");
                return;
            }

            HasActiveTransfer = true;

            foreach (var destination in profile.DestinationFolders)
            {
                profile.DestinationVolumeSerials.TryGetValue(destination, out string? destSerial);
                if (string.IsNullOrWhiteSpace(destSerial))
                {
                    destSerial = _volumeManager.GetSerialForPath(destination);
                }

                var job = new SyncJob
                {
                    Name = $"{profile.Name} ➔ {destination}",
                    SideA = profile.SourceFolder,
                    SideB = destination,
                    SideAVolumeSerial = !string.IsNullOrWhiteSpace(profile.SourceVolumeSerial)
                        ? profile.SourceVolumeSerial
                        : _volumeManager.GetSerialForPath(profile.SourceFolder),
                    SideBVolumeSerial = destSerial ?? string.Empty,
                    ProjectName = ActiveProjectName,
                    ShootDay = ActiveShootDay,
                    VerificationMode = profile.VerificationMode,
                    ProxyMode = profile.ProxyMode,
                    Ignore = profile.Ignore,
                    HashRetries = profile.HashRetries > 0 ? profile.HashRetries : 3,
                    Status = SyncJobStatus.Queued
                };

                _pipelineManager.Enqueue(job);
            }

            RefreshPipelineUI();
            UpdateVolumeBusyLocks();
        }

        // --- ACTIVE TRANSFER & QUEUE CONTROL COMMANDS ---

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
        private void CancelActiveJob()
        {
            _activeTransferCts?.Cancel();
        }

        [RelayCommand]
        private void MoveJobUp(SyncJob? job)
        {
            if (job != null) _pipelineManager.MoveUp(job.Id);
        }

        [RelayCommand]
        private void MoveJobDown(SyncJob? job)
        {
            if (job != null) _pipelineManager.MoveDown(job.Id);
        }

        [RelayCommand]
        private void CancelQueuedJob(SyncJob? job)
        {
            if (job != null) _pipelineManager.Cancel(job.Id);
        }

        // --- ENGINE BACKGROUND LOOP ---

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
                        CurrentJobData = "Scanning folder tree...";
                        CurrentActionText = "Scanning deltas:";
                        CurrentActiveFile = job.SideA;
                        IsTransferPaused = false;
                        PauseButtonText = "⏸ Pause";
                        UpdateVolumeBusyLocks();
                    });

                    var cts = new System.Threading.CancellationTokenSource();
                    _activeTransferCts = cts;

                    try
                    {
                        await syncController.ExecuteJobAsync(
                            job,
                            progress,
                            cts.Token,
                            _pauseGate);
                    }
                    finally
                    {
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
                            _pipelineManager.ClearCurrentJob();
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
                    });
                }
                else
                {
                    await Task.Delay(500);
                }
            }
        }

        [RelayCommand]
        private void TogglePipeline()
        {
            IsPipelineVisible = !IsPipelineVisible;
        }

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

        // --- PROFILE BUILDER SAVE & SERIAL CAPTURE ---

        public bool TrySaveSyncProfile()
        {
            ClearBuilderValidation();

            string trimmedName = ProfileName?.Trim() ?? string.Empty;
            string trimmedSource = SourceFolderPath?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(trimmedName))
            {
                SetBuilderValidation("Please enter a profile name.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(trimmedSource))
            {
                SetBuilderValidation("Please select a source folder.");
                return false;
            }

            if (DestinationPaths.Count == 0)
            {
                SetBuilderValidation("Please add at least one destination target folder.");
                return false;
            }

            foreach (var dest in DestinationPaths)
            {
                try
                {
                    if (MasterSyncController.ArePathsOverlapping(trimmedSource, dest))
                    {
                        SetBuilderValidation($"Source and target '{dest}' cannot be identical or nested inside one another.");
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    SetBuilderValidation($"Invalid folder path '{dest}': {ex.Message}");
                    return false;
                }
            }

            string sourceSerial = _volumeManager.GetSerialForPath(trimmedSource);
            var destSerials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dest in DestinationPaths)
            {
                string s = _volumeManager.GetSerialForPath(dest);
                if (!string.IsNullOrWhiteSpace(s))
                {
                    destSerials[dest] = s;
                }
            }

            if (!string.IsNullOrEmpty(_editingProfileId))
            {
                var existing = SavedProfiles.FirstOrDefault(p => p.SyncID == _editingProfileId);
                if (existing != null)
                {
                    bool wasWatching = _watchdogManager.IsWatching(existing.SyncID);
                    if (wasWatching)
                    {
                        _watchdogManager.StopWatchdog(existing.SyncID);
                    }

                    existing.Name = trimmedName;
                    existing.SourceFolder = trimmedSource;
                    existing.SourceVolumeSerial = sourceSerial;
                    existing.DestinationFolders = DestinationPaths.ToList();
                    existing.DestinationVolumeSerials = destSerials;
                    existing.VerificationMode = SelectedVerificationMode;
                    existing.ProxyMode = SelectedProxyMode;
                    existing.Ignore = CustomIgnorePatterns?.Trim() ?? string.Empty;
                    existing.NotifyDestinationsChanged();

                    _stateManager.SaveSyncProfiles(SavedProfiles.ToList());

                    if (wasWatching && Directory.Exists(existing.SourceFolder))
                    {
                        var appSettings = _stateManager.LoadSettings();
                        var ignores = ScannerOptions.ParseCsvList(appSettings.GlobalIgnores, existing.Ignore);
                        existing.IsWatchdogActive = _watchdogManager.ToggleWatchdog(existing, ignores);
                    }
                    else
                    {
                        existing.IsWatchdogActive = false;
                    }

                    ShowProfilesBanner($"Updated profile '{existing.Name}'.");
                    ResetProfileBuilderForm();
                    return true;
                }
            }

            var newProfile = new SyncProfile
            {
                Name = trimmedName,
                SourceFolder = trimmedSource,
                SourceVolumeSerial = sourceSerial,
                DestinationFolders = DestinationPaths.ToList(),
                DestinationVolumeSerials = destSerials,
                VerificationMode = SelectedVerificationMode,
                ProxyMode = SelectedProxyMode,
                Ignore = CustomIgnorePatterns?.Trim() ?? string.Empty,
                HashRetries = 3
            };

            SavedProfiles.Add(newProfile);
            _stateManager.SaveSyncProfiles(SavedProfiles.ToList());
            ShowProfilesBanner($"Created profile '{newProfile.Name}'.");

            ResetProfileBuilderForm();
            return true;
        }

        [RelayCommand]
        private void SaveSyncProfile() => TrySaveSyncProfile();

        [RelayCommand]
        private void RemoveDestination(string path)
        {
            if (DestinationPaths.Contains(path))
            {
                DestinationPaths.Remove(path);
            }
        }

        public void ResetProfileBuilderForm()
        {
            var settings = _stateManager.LoadSettings();
            _editingProfileId = null;
            ProfileBuilderTitle = "NEW SYNC PROFILE";
            ProfileBuilderSaveText = "Save Sync Profile";
            ClearBuilderValidation();

            ProfileName = "New Camera Offload";
            SourceFolderPath = string.Empty;
            DestinationPaths.Clear();
            SelectedVerificationMode = MatchVerificationOption(settings.DefaultHashAlgo);
            SelectedProxyMode = "Standard (Sync Everything)";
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

        private void ShowProfilesBanner(string message)
        {
            ProfilesStatusMessage = message;
            HasProfilesStatusMessage = !string.IsNullOrWhiteSpace(message);
        }

        private void ShowHardwareBanner(string message)
        {
            HardwareBannerMessage = message;
            HasHardwareBannerMessage = !string.IsNullOrWhiteSpace(message);
        }

        private string MatchVerificationOption(string? saved)
        {
            if (string.IsNullOrWhiteSpace(saved)) return VerificationModes[0];
            var exact = VerificationModes.FirstOrDefault(m => string.Equals(m, saved, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            if (saved.Contains("xxHash", StringComparison.OrdinalIgnoreCase)) return VerificationModes[0];
            if (saved.Contains("SHA1", StringComparison.OrdinalIgnoreCase)) return VerificationModes[1];
            if (saved.Contains("MD5", StringComparison.OrdinalIgnoreCase)) return VerificationModes[2];
            return VerificationModes[3];
        }

        private string MatchProxyOption(string? saved)
        {
            if (string.IsNullOrWhiteSpace(saved)) return ProxyModes[0];
            var exact = ProxyModes.FirstOrDefault(m => string.Equals(m, saved, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            if (saved.Contains("Proxies Only", StringComparison.OrdinalIgnoreCase)) return ProxyModes[1];
            if (saved.Contains("Exclude Heavy", StringComparison.OrdinalIgnoreCase)) return ProxyModes[2];
            return ProxyModes[0];
        }

        public void Dispose()
        {
            _activeTransferCts?.Cancel();
            _watchdogManager.Dispose();
        }
    }
}
