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
using System.Linq;
using System.Threading.Tasks;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel : ViewModelBase
    {
        private readonly PipelineManager _pipelineManager;
        private readonly VolumeManager _volumeManager;
        private readonly StateManager _stateManager;
        private readonly AsyncPauseGate _pauseGate = new();

        // --- HARDWARE ---
        [ObservableProperty] private string _hardwareStatus = "Scanning for drives...";
        [ObservableProperty] private ObservableCollection<VolumeEntity> _activeVolumes = new();

        // --- NAVIGATION STATE ---
        [ObservableProperty] private bool _isOffloadViewVisible = false;
        [ObservableProperty] private bool _isProfilesViewVisible = true; // Default view
        [ObservableProperty] private bool _isCloudViewVisible = false;

        // --- SAVED PROFILES ---
        [ObservableProperty] private ObservableCollection<SyncProfile> _savedProfiles = new();

        // --- SMART FOOTER (PIPELINE & ACTIVE TRANSFER) ---
        [ObservableProperty] private bool _hasActiveTransfer = false;
        [ObservableProperty] private bool _isPipelineVisible = false;

        [ObservableProperty] private ObservableCollection<SyncJob> _pipelineQueue = new();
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

            _pipelineManager.QueueChanged += () => Dispatcher.UIThread.Post(RefreshPipelineUI);

            _volumeManager.DrivesChanged += async () =>
            {
                await Task.Delay(1000);
                Dispatcher.UIThread.Post(RefreshHardwareStatus);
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

        // --- PROFILE QA COMMANDS ---
        private void LoadSavedProfiles()
        {
            var profiles = _stateManager.LoadSyncProfiles();
            SavedProfiles.Clear();
            foreach (var p in profiles) SavedProfiles.Add(p);
        }

        [RelayCommand]
        private void SyncNow(SyncProfile profile)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.SourceFolder) || profile.DestinationFolders.Count == 0)
                return;

            // Reveal the Smart Footer
            HasActiveTransfer = true;

            // Loop through all saved destinations and create a job for each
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

        [RelayCommand]
        private void EditProfile(SyncProfile profile)
        {
            // TODO (Phase 2): Open Profile Builder popup with this profile's data
        }

        [RelayCommand]
        private void ToggleWatchdog(SyncProfile profile)
        {
            // TODO (Phase 2): Activate background polling for this profile
        }

        [RelayCommand]
        private void DeleteProfile(SyncProfile profile)
        {
            if (profile == null) return;

            SavedProfiles.Remove(profile);
            _stateManager.SaveSyncProfiles(SavedProfiles.ToList());
        }

        // --- ACTIVE TRANSFER CONTROL COMMANDS ---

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
            // Triggers OperationCanceledException in TransferEngine / AsyncPauseGate immediately
            _activeTransferCts?.Cancel();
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

                    _activeTransferCts = new System.Threading.CancellationTokenSource();

                    try
                    {
                        await syncController.ExecuteJobAsync(
                            job,
                            progress,
                            _activeTransferCts.Token,
                            _pauseGate);
                    }
                    catch (OperationCanceledException)
                    {
                        Dispatcher.UIThread.Post(() => CurrentActionText = "ABORTING...");
                        await Task.Delay(500);
                    }
                    finally
                    {
                        _pauseGate.Resume();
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
            PipelineQueue.Clear();
            foreach (var job in _pipelineManager.Queue) PipelineQueue.Add(job);
            CurrentJob = _pipelineManager.CurrentJob;

            if (CurrentJob == null && PipelineQueue.Count == 0)
            {
                HasActiveTransfer = false;
                IsPipelineVisible = false;
            }
        }

        // --- PROFILE BUILDER COMMANDS ---

        [RelayCommand]
        private void SaveSyncProfile()
        {
            if (string.IsNullOrWhiteSpace(SourceFolderPath) || DestinationPaths.Count == 0) return;

            var profiles = _stateManager.LoadSyncProfiles();

            var newProfile = new SyncProfile
            {
                Name = ProfileName,
                SourceFolder = SourceFolderPath,
                DestinationFolders = DestinationPaths.ToList(),
                VerificationMode = SelectedVerificationMode,
                ProxyMode = SelectedProxyMode,
                Ignore = CustomIgnorePatterns.Trim(),
                HashRetries = 3
            };

            profiles.Add(newProfile);
            _stateManager.SaveSyncProfiles(profiles);

            SavedProfiles.Add(newProfile);

            ProfileName = "New Camera Offload";
            SourceFolderPath = string.Empty;
            DestinationPaths.Clear();
            SelectedVerificationMode = "xxHash64 (Ultra-Fast Camera Standard)";
            SelectedProxyMode = "Standard (Sync Everything)";
            CustomIgnorePatterns = string.Empty;
        }

        [RelayCommand]
        private void RemoveDestination(string path)
        {
            if (DestinationPaths.Contains(path))
            {
                DestinationPaths.Remove(path);
            }
        }
    }
}
