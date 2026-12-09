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
        private readonly AsyncPauseGate _pauseGate = new();
        private string? _editingProfileId;

        public event Action? RequestOpenProfileBuilder;

        // --- HARDWARE ---
        [ObservableProperty] private string _hardwareStatus = "Scanning for drives...";
        [ObservableProperty] private ObservableCollection<VolumeEntity> _activeVolumes = new();

        // --- NAVIGATION STATE ---
        [ObservableProperty] private bool _isOffloadViewVisible = false;
        [ObservableProperty] private bool _isProfilesViewVisible = true;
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

        // Granular UI feedback properties
        [ObservableProperty] private string _currentActionText = "Preparing...";
        [ObservableProperty] private string _currentActiveFile = "";

        // Pause & Cancel states
        [ObservableProperty] private bool _isTransferPaused = false;
        [ObservableProperty] private string _pauseButtonText = "⏸ Pause";
        private System.Threading.CancellationTokenSource? _activeTransferCts;

        // --- PROFILE BUILDER PROPERTIES ---
        [ObservableProperty] private string _profileBuilderTitle = "NEW SYNC PROFILE";
        [ObservableProperty] private string _profileBuilderSaveText = "Save Sync Profile";
        [ObservableProperty] private string _profileValidationError = string.Empty;
        [ObservableProperty] private bool _hasProfileValidationError = false;

        [ObservableProperty]
        private string _profileName = "New Camera Offload";
        [ObservableProperty]
        private string _sourceFolderPath = string.Empty;
        [ObservableProperty]
        private ObservableCollection<string> _destinationPaths = new();
        [ObservableProperty]
        private List<string> _verificationModes = new()
        {
            "xxHash64 (Ultra-Fast Camera Standard)",
            "SHA1 (Fast & Secure)",
            "MD5 (Legacy)",
            "None (Fast Copy)"
        };
        [ObservableProperty]
        private string _selectedVerificationMode = "xxHash64 (Ultra-Fast Camera Standard)";
        [ObservableProperty]
        private List<string> _proxyModes = new()
        {
            "Standard (Sync Everything)",
            "Proxies Only",
            "Exclude Heavy RAW"
        };
        [ObservableProperty]
        private string _selectedProxyMode = "Standard (Sync Everything)";
        [ObservableProperty]
        private string _customIgnorePatterns = string.Empty;

        public MainWindowViewModel()
        {
            _pipelineManager = new PipelineManager();
            _volumeManager = new VolumeManager();
            _stateManager = new StateManager();
            _watchdogManager = new WatchdogManager();

            _pipelineManager.QueueChanged += () => Dispatcher.UIThread.Post(RefreshPipelineUI);

            _volumeManager.DrivesChanged += async () =>
            {
                await Task.Delay(1000);
                Dispatcher.UIThread.Post(RefreshHardwareStatus);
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
            Task.Run(ProcessPipelineAsync);
        }

        // --- NAVIGATION COMMANDS ---
        [RelayCommand]
        private void NavigateTo(string page)
        {
            IsOffloadViewVisible = (page == "Offload");
            IsProfilesViewVisible = (page == "Profiles");
            IsCloudViewVisible = (page == "Cloud");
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

            if (! _watchdogManager.IsWatching(profile.SyncID) &&
                (string.IsNullOrWhiteSpace(profile.SourceFolder) || !Directory.Exists(profile.SourceFolder)))
            {
                profile.IsWatchdogActive = false;
                ShowProfilesBanner($"Cannot start Watchdog for '{profile.Name}': Source folder '{profile.SourceFolder}' is offline or missing.");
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

            if (!Directory.Exists(profile.SourceFolder))
            {
                ShowProfilesBanner($"Cannot sync '{profile.Name}': Source folder '{profile.SourceFolder}' is not accessible.");
                return;
            }

            HasActiveTransfer = true;

            foreach (var destination in profile.DestinationFolders)
            {
                var job = new SyncJob
                {
                    Name = $"{profile.Name} ➔ {destination}",
                    SideA = profile.SourceFolder,
                    SideB = destination,
                    VerificationMode = profile.VerificationMode,
                    ProxyMode = profile.ProxyMode,
                    Ignore = profile.Ignore,
                    HashRetries = profile.HashRetries > 0 ? profile.HashRetries : 3,
                    Status = SyncJobStatus.Queued
                };

                _pipelineManager.Enqueue(job);
            }

            RefreshPipelineUI();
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
                        _pipelineManager.ClearCurrentJob();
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
                    });
                }
                else
                {
                    await Task.Delay(500);
                }
            }
        }

        // --- FOOTER COMMANDS ---
        [RelayCommand]
        private void TogglePipeline()
        {
            IsPipelineVisible = !IsPipelineVisible;
        }

        // --- HARDWARE METHODS ---
        private void RefreshHardwareStatus()
        {
            var activeDrives = _volumeManager.GetActiveDrives();
            HardwareStatus = $"Active Volumes Detected: {activeDrives.Count}";

            ActiveVolumes.Clear();
            foreach (var drive in activeDrives) ActiveVolumes.Add(drive);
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

        // --- PROFILE BUILDER SAVE & VALIDATION ---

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
                    existing.DestinationFolders = DestinationPaths.ToList();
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
                DestinationFolders = DestinationPaths.ToList(),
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
            _editingProfileId = null;
            ProfileBuilderTitle = "NEW SYNC PROFILE";
            ProfileBuilderSaveText = "Save Sync Profile";
            ClearBuilderValidation();

            ProfileName = "New Camera Offload";
            SourceFolderPath = string.Empty;
            DestinationPaths.Clear();
            SelectedVerificationMode = "xxHash64 (Ultra-Fast Camera Standard)";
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
