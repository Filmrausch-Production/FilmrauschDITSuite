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
        [ObservableProperty] private string _currentJobData = "0.00 GB / 0.00 GB"; // NEW PROPERTY

        // New granular UI feedback properties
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
        private List<string> _verificationModes = new() { "SHA1 (Fast & Secure)", "MD5 (Legacy)", "None (Fast Copy)" };
        [ObservableProperty]
        private string _selectedVerificationMode = "SHA1 (Fast & Secure)";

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
                    Status = SyncJobStatus.Queued
                };

                _pipelineManager.Enqueue(job);
            }

            RefreshPipelineUI();
        }

        [RelayCommand]
        private void EditProfile(SyncProfile profile)
        {
            // TODO: Open Profile Builder popup with this profile's data
        }

        [RelayCommand]
        private void ToggleWatchdog(SyncProfile profile)
        {
            // TODO: Activate background polling for this profile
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
            PauseButtonText = IsTransferPaused ? "▶ Resume" : "⏸ Pause";

            CurrentActionText = IsTransferPaused ? "PAUSED:" : "Copying:";

            // NOTE: To make this physically freeze the IO engine, you will pass a 
            // ManualResetEventSlim into your MasterSyncController and call .Reset() / .Set() here.
        }

        [RelayCommand]
        private void CancelActiveJob()
        {
            // Triggers the OperationCanceledException in the engine loop
            _activeTransferCts?.Cancel();
        }

        // --- ENGINE BACKGROUND LOOP ---

        private async Task ProcessPipelineAsync()
        {
            var syncController = new FilmrauschDITSuite.IO.MasterSyncController();

            var progress = new Progress<JobProgress>(p =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    // Update UI only if not paused (so the UI freezes in place)
                    if (!IsTransferPaused)
                    {
                        CurrentJobProgress = p.Percentage;
                        CurrentJobSpeed = $"{p.FilesCompleted} / {p.TotalFiles} Files Done";
                        CurrentActiveFile = p.CurrentFileName;
                        CurrentActionText = p.Percentage >= 100 ? "Hashing..." : "Copying:";
                    }
                });
            });

            while (true)
            {
                var job = _pipelineManager.GetNextJob();
                if (job != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        CurrentJob = job;
                        CurrentActionText = "Scanning deltas...";
                        CurrentActiveFile = job.SideA;
                        IsTransferPaused = false;
                        PauseButtonText = "⏸ Pause";
                    });

                    // Generate a fresh cancellation token for this specific job
                    _activeTransferCts = new System.Threading.CancellationTokenSource();

                    try
                    {
                        // Execute Native File IO with Cancellation Support
                        await syncController.ExecuteJobAsync(job, progress, _activeTransferCts.Token);
                    }
                    catch (System.OperationCanceledException)
                    {
                        Dispatcher.UIThread.Post(() => CurrentActionText = "ABORTING...");
                        await Task.Delay(1000); // Give the engine a moment to release file locks
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        CurrentJob = null;
                        CurrentJobProgress = 0;
                        CurrentActionText = "";
                        CurrentActiveFile = "";
                        RefreshPipelineUI();
                    });
                }
                else
                {
                    await Task.Delay(1000);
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

            // Auto-hide footer if nothing is running and queue is empty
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
            // Don't save if the user left the source or destinations empty
            if (string.IsNullOrWhiteSpace(SourceFolderPath) || DestinationPaths.Count == 0) return;

            var profiles = _stateManager.LoadSyncProfiles();

            var newProfile = new SyncProfile
            {
                Name = ProfileName,
                SourceFolder = SourceFolderPath,
                DestinationFolders = DestinationPaths.ToList(),
                VerificationMode = SelectedVerificationMode,
                HashRetries = 3
            };

            // Save to the JSON file
            profiles.Add(newProfile);
            _stateManager.SaveSyncProfiles(profiles);

            // Force the UI list to update instantly so the new card appears!
            SavedProfiles.Add(newProfile);

            // Clear the form fields for the next time the popup opens
            ProfileName = "New Camera Offload";
            SourceFolderPath = string.Empty;
            DestinationPaths.Clear();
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