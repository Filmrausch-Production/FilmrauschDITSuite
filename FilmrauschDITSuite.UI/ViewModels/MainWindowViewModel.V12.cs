using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Sharing;
using FilmrauschDITSuite.IO.Sharing;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // =========================================================================
        // v1.2 — COLLAPSIBLE RIGHT-HAND JOBS PANEL (Boards 01 & 02)
        // =========================================================================
        [ObservableProperty] private bool _isJobsPanelOpen = false;
        [ObservableProperty] private ObservableCollection<SyncJob> _runningJobsList = new();
        [ObservableProperty] private ObservableCollection<SyncJob> _doneJobsList = new();
        [ObservableProperty] private int _jobsPanelTabIndex = 0; // 0 = Running, 1 = Queued, 2 = Done

        public string RunningJobsTabLabel => $"Running {RunningJobsList.Count}";
        public string QueuedJobsTabLabel => $"Queued {PipelineQueue.Count}";
        public string DoneJobsTabLabel => $"Done {DoneJobsList.Count}";
        public bool IsJobsRunningTab => JobsPanelTabIndex == 0;
        public bool IsJobsQueuedTab => JobsPanelTabIndex == 1;
        public bool IsJobsDoneTab => JobsPanelTabIndex == 2;

        partial void OnIsJobsPanelOpenChanged(bool value) => OnPropertyChanged(nameof(JobsDrawerToggleGlyph));

        partial void OnJobsPanelTabIndexChanged(int value)
        {
            OnPropertyChanged(nameof(IsJobsRunningTab));
            OnPropertyChanged(nameof(IsJobsQueuedTab));
            OnPropertyChanged(nameof(IsJobsDoneTab));
        }

        [RelayCommand]
        private void SelectJobsPanelTab(string tabIndexStr)
        {
            if (int.TryParse(tabIndexStr, out int idx)) JobsPanelTabIndex = idx;
        }

        [RelayCommand]
        private void OpenReportsFromJobsPanel()
        {
            IsOffloadViewVisible = false;
            IsProfilesViewVisible = false;
            IsProxyViewVisible = false;
            IsCloudViewVisible = false;
            IsReportsViewVisible = true;
            ReloadTransferHistory();
        }

        [RelayCommand]
        private void ToggleJobsPanel() => IsJobsPanelOpen = !IsJobsPanelOpen;

        public void RefreshV12JobsPanel()
        {
            RunningJobsList.Clear();
            foreach (var aj in _pipelineManager.GetActiveJobsSnapshot()) RunningJobsList.Add(aj);
            DoneJobsList.Clear();
            foreach (var cj in _pipelineManager.GetCompletedJobsSnapshot()) DoneJobsList.Add(cj);
            OnPropertyChanged(nameof(RunningJobsTabLabel));
            OnPropertyChanged(nameof(QueuedJobsTabLabel));
            OnPropertyChanged(nameof(DoneJobsTabLabel));
            NotifyShellJobCountsChanged();
        }

        // =========================================================================
        // v1.2 — HARDWARE BAY COLLAPSIBLE CLOUD & SYSTEM DRIVES (Board 01 / C5)
        // =========================================================================
        [ObservableProperty] private bool _isCloudDrivesExpanded = false;
        [ObservableProperty] private bool _isSystemDriveExpanded = false;
        [ObservableProperty] private ObservableCollection<VolumeEntity> _cloudVolumes = new();
        [ObservableProperty] private ObservableCollection<VolumeEntity> _systemVolumes = new();
        [ObservableProperty] private ObservableCollection<VolumeEntity> _primaryVolumes = new();

        public string CloudDrivesHeader => $"Cloud drives ({CloudVolumes.Count})";
        public bool HasCloudVolumes => CloudVolumes.Count > 0;
        public bool HasSystemVolumes => SystemVolumes.Count > 0;

        [RelayCommand] private void ToggleCloudDrivesExpanded() => IsCloudDrivesExpanded = !IsCloudDrivesExpanded;
        [RelayCommand] private void ToggleSystemDriveExpanded() => IsSystemDriveExpanded = !IsSystemDriveExpanded;

        public void PartitionHardwareBayVolumes()
        {
            var groups = HardwareBayPartitioner.Partition(ActiveVolumes);

            ProjectVolumes.Clear();
            foreach (var v in groups.ProjectVolumes) ProjectVolumes.Add(v);

            PrimaryVolumes.Clear();
            foreach (var v in groups.OtherVolumes) PrimaryVolumes.Add(v);

            CloudVolumes.Clear();
            foreach (var v in groups.CloudVolumes) CloudVolumes.Add(v);

            SystemVolumes.Clear();
            foreach (var v in groups.SystemVolumes) SystemVolumes.Add(v);

            HasProjectVolumes = ProjectVolumes.Count > 0;
            OtherVolumesHeader = HasProjectVolumes ? "Other mounted drives" : "Mounted drives";

            OnPropertyChanged(nameof(CloudDrivesHeader));
            OnPropertyChanged(nameof(HasCloudVolumes));
            OnPropertyChanged(nameof(HasSystemVolumes));
        }

        // =========================================================================
        // v1.2 — PROJECT PANEL POPOVER (Board 04) & HEADER TARGETS CHIP (Board 01)
        // =========================================================================
        [ObservableProperty] private bool _isProjectPanelOpen = false;

        public string HeaderTargetsStatusText
        {
            get
            {
                int total = OffloadDestinationRoots.Count;
                if (total == 0) return "Targets 0/0";
                int online = OffloadDestinationRoots.Count(r =>
                {
                    try
                    {
                        string? root = Path.GetPathRoot(r);
                        return !string.IsNullOrEmpty(root) && Directory.Exists(root);
                    }
                    catch { return false; }
                });
                return $"Targets {online}/{total} online";
            }
        }

        public string HeaderTargetsStatusColor
        {
            get
            {
                int total = OffloadDestinationRoots.Count;
                if (total == 0) return "#71717A";
                int online = OffloadDestinationRoots.Count(r =>
                {
                    try { var rt = Path.GetPathRoot(r); return !string.IsNullOrEmpty(rt) && Directory.Exists(rt); }
                    catch { return false; }
                });
                return online == total ? "#10B981" : "#EF4444";
            }
        }

        [RelayCommand]
        private void ToggleProjectPanel()
        {
            if (IsNoProject(ActiveProject)) return;
            IsProjectPanelOpen = !IsProjectPanelOpen;
        }

        [RelayCommand]
        private void CloseProjectPanel() => IsProjectPanelOpen = false;

        // =========================================================================
        // v1.2 — OVERRIDE DRAWER (Board 03) & SAVE-AS-PRESET MODAL (Board 03b)
        // =========================================================================
        [ObservableProperty] private bool _isOverrideDrawerOpen = false;
        [ObservableProperty] private bool _isSavePresetModalOpen = false;
        [ObservableProperty] private OffloadVerificationTiming _offloadVerificationTiming = OffloadVerificationTiming.AtEndOfTransfer;
        [ObservableProperty] private bool _offloadIgnoreHiddenFiles = true;
        [ObservableProperty] private string _activeOffloadPresetName = string.Empty;
        [ObservableProperty] private string _savePresetName = string.Empty;
        [ObservableProperty] private bool _savePresetLinkDriveSerial = true;
        [ObservableProperty] private bool _savePresetLinkCamera = true;
        [ObservableProperty] private bool _savePresetAutoStart = false;

        public bool IsOffloadVerifyPerClip
        {
            get => OffloadVerificationTiming == OffloadVerificationTiming.AfterEachClip;
            set
            {
                if (value) OffloadVerificationTiming = OffloadVerificationTiming.AfterEachClip;
                OnPropertyChanged(nameof(IsOffloadVerifyPerClip));
                OnPropertyChanged(nameof(IsOffloadVerifyAtEnd));
                OnPropertyChanged(nameof(OffloadVerifyTimingChipText));
                OnPropertyChanged(nameof(OverrideDifferenceCount));
                OnPropertyChanged(nameof(OverrideDifferenceBadge));
            }
        }

        public bool IsOffloadVerifyAtEnd
        {
            get => OffloadVerificationTiming == OffloadVerificationTiming.AtEndOfTransfer;
            set
            {
                if (value) OffloadVerificationTiming = OffloadVerificationTiming.AtEndOfTransfer;
                OnPropertyChanged(nameof(IsOffloadVerifyPerClip));
                OnPropertyChanged(nameof(IsOffloadVerifyAtEnd));
                OnPropertyChanged(nameof(OffloadVerifyTimingChipText));
                OnPropertyChanged(nameof(OverrideDifferenceCount));
                OnPropertyChanged(nameof(OverrideDifferenceBadge));
            }
        }

        public string OffloadVerifyTimingChipText => OffloadVerificationTiming == OffloadVerificationTiming.AfterEachClip
            ? "Verify: per clip"
            : "Verify: end of transfer";

        public int OverrideDifferenceCount
        {
            get
            {
                if (ActiveProject == null || IsNoProject(ActiveProject)) return 0;
                int diff = 0;
                if (OffloadVerificationTiming != ActiveProject.OffloadVerifyTiming) diff++;
                if (OffloadSkipExistingVerified != ActiveProject.OffloadSkipExistingVerified) diff++;
                if (OffloadIgnoreHiddenFiles != ActiveProject.OffloadIgnoreHiddenFiles) diff++;
                if (OffloadAutoGenerateProxies != ActiveProject.OffloadAutoGenerateProxies) diff++;
                if (OffloadAutoEjectSource != ActiveProject.OffloadAutoEjectSource) diff++;
                if (OffloadFakeFormatBeforeEject != ActiveProject.OffloadFakeFormatBeforeEject) diff++;
                if (!string.Equals(OffloadVerificationMode, ActiveProject.OffloadVerificationMode, StringComparison.OrdinalIgnoreCase)) diff++;
                if (!string.Equals(OffloadFolderTemplate, ActiveProject.OffloadFolderTemplate, StringComparison.Ordinal)) diff++;
                return diff;
            }
        }

        public string OverrideDifferenceBadge => OverrideDifferenceCount == 0
            ? "Matches project"
            : $"{OverrideDifferenceCount} difference(s)";

        [RelayCommand] private void OpenOverrideDrawer() => IsOverrideDrawerOpen = true;
        [RelayCommand] private void CloseOverrideDrawer() => IsOverrideDrawerOpen = false;

        [RelayCommand]
        private void ResetOffloadOverridesToProjectDefaults()
        {
            if (ActiveProject == null || IsNoProject(ActiveProject)) return;
            OffloadVerificationMode = string.IsNullOrWhiteSpace(ActiveProject.OffloadVerificationMode)
                ? "xxHash3-64 (Next-Gen Ultra-Fast)"
                : ActiveProject.OffloadVerificationMode;
            OffloadVerificationTiming = ActiveProject.OffloadVerifyTiming;
            OffloadSkipExistingVerified = ActiveProject.OffloadSkipExistingVerified;
            OffloadIgnoreHiddenFiles = ActiveProject.OffloadIgnoreHiddenFiles;
            OffloadAutoGenerateProxies = ActiveProject.OffloadAutoGenerateProxies;
            OffloadAutoEjectSource = ActiveProject.OffloadAutoEjectSource;
            OffloadFakeFormatBeforeEject = ActiveProject.OffloadFakeFormatBeforeEject;
            if (!string.IsNullOrWhiteSpace(ActiveProject.OffloadFolderTemplate))
                OffloadFolderTemplate = ActiveProject.OffloadFolderTemplate;
            ActiveOffloadPresetName = string.Empty;
            OnPropertyChanged(nameof(IsOffloadVerifyAtEnd));
            OnPropertyChanged(nameof(IsOffloadVerifyPerClip));
            OnPropertyChanged(nameof(OffloadVerifyTimingChipText));
            OnPropertyChanged(nameof(OverrideDifferenceCount));
            OnPropertyChanged(nameof(OverrideDifferenceBadge));
            ShowGlobalStatus("Reset offload options to project defaults.");
        }

        [RelayCommand]
        private void OpenSavePresetModal()
        {
            SavePresetName = string.IsNullOrWhiteSpace(OffloadCameraLabel)
                ? "Custom Preset"
                : $"{ActiveProject?.Name ?? "Project"} • {OffloadCameraLabel}";
            SavePresetLinkDriveSerial = !string.IsNullOrWhiteSpace(OffloadSourcePath);
            SavePresetLinkCamera = !string.IsNullOrWhiteSpace(OffloadCameraLabel);
            SavePresetAutoStart = false;
            IsSavePresetModalOpen = true;
        }

        [RelayCommand] private void CloseSavePresetModal() => IsSavePresetModalOpen = false;

        [RelayCommand]
        private void SaveCurrentOverrideAsPreset()
        {
            if (ActiveProject == null || IsNoProject(ActiveProject)) return;
            string name = string.IsNullOrWhiteSpace(SavePresetName) ? "Custom Preset" : SavePresetName.Trim();

            // Spec C3 (Board 03b): Store ONLY differences from project defaults so future project changes flow through!
            var preset = new ProjectOffloadPreset { Name = name, AutoStartOnRecognition = SavePresetAutoStart };
            if (OffloadVerificationTiming != ActiveProject.OffloadVerifyTiming) preset.VerificationTiming = OffloadVerificationTiming;
            if (OffloadSkipExistingVerified != ActiveProject.OffloadSkipExistingVerified) preset.SkipExistingVerified = OffloadSkipExistingVerified;
            if (OffloadIgnoreHiddenFiles != ActiveProject.OffloadIgnoreHiddenFiles) preset.IgnoreHiddenFiles = OffloadIgnoreHiddenFiles;
            if (OffloadAutoGenerateProxies != ActiveProject.OffloadAutoGenerateProxies) preset.AutoGenerateProxies = OffloadAutoGenerateProxies;
            if (OffloadAutoEjectSource != ActiveProject.OffloadAutoEjectSource) preset.AutoEjectSource = OffloadAutoEjectSource;
            if (OffloadFakeFormatBeforeEject != ActiveProject.OffloadFakeFormatBeforeEject) preset.FakeFormatBeforeEject = OffloadFakeFormatBeforeEject;
            if (!string.Equals(OffloadVerificationMode, ActiveProject.OffloadVerificationMode, StringComparison.OrdinalIgnoreCase)) preset.ChecksumAlgorithm = OffloadVerificationMode;
            if (!string.Equals(OffloadFolderTemplate, ActiveProject.OffloadFolderTemplate, StringComparison.Ordinal)) preset.FolderTokenTemplate = OffloadFolderTemplate;

            if (SavePresetLinkDriveSerial && !string.IsNullOrWhiteSpace(OffloadSourcePath))
            {
                string hw = _volumeManager.GetHardwareIdForPath(OffloadSourcePath);
                if (!string.IsNullOrWhiteSpace(hw)) preset.LinkedDriveSerials.Add(hw);
            }
            if (SavePresetLinkCamera && !string.IsNullOrWhiteSpace(OffloadCameraLabel))
            {
                preset.LinkedCameraNames.Add(OffloadCameraLabel.Trim());
            }

            ActiveProject.DiffPresets.Add(preset);
            PersistRealProjects();
            ActiveOffloadPresetName = preset.Name;
            IsSavePresetModalOpen = false;
            IsOverrideDrawerOpen = false;
            ShowGlobalStatus($"Saved diff-only preset '{preset.Name}' ({preset.DifferenceChips.Count} difference(s)).");
        }

        // =========================================================================
        // v1.2 — CONFLICT RESOLVER MODAL (Board 05 / Spec B2)
        // =========================================================================
        [ObservableProperty] private bool _isConflictResolverOpen = false;
        [ObservableProperty] private ObservableCollection<OffloadConflictItem> _offloadConflictItems = new();
        [ObservableProperty] private string _conflictResolverSubtitle = string.Empty;

        public string ConflictResolutionCounterText
            => $"{OffloadConflictItems.Count(c => c.IsResolved)} of {OffloadConflictItems.Count} conflicts decided";

        public bool AreAllConflictsResolved => OffloadConflictItems.Count > 0 && OffloadConflictItems.All(c => c.IsResolved);

        public void OpenConflictResolver(OffloadPreFlightResult preflight)
        {
            OffloadConflictItems.Clear();
            foreach (var c in preflight.Conflicts)
            {
                c.PropertyChanged += (_, _) =>
                {
                    OnPropertyChanged(nameof(ConflictResolutionCounterText));
                    OnPropertyChanged(nameof(AreAllConflictsResolved));
                };
                OffloadConflictItems.Add(c);
            }
            ConflictResolverSubtitle = $"{OffloadCameraLabel}_{OffloadRollLabel} • Nothing is overwritten without your choice.";
            OnPropertyChanged(nameof(ConflictResolutionCounterText));
            OnPropertyChanged(nameof(AreAllConflictsResolved));
            IsConflictResolverOpen = true;
        }

        [RelayCommand] private void CloseConflictResolver() => IsConflictResolverOpen = false;

        [RelayCommand]
        private void BulkResolveSelectedConflicts(string actionName)
        {
            OffloadConflictAction action = actionName switch
            {
                "Overwrite" => OffloadConflictAction.Overwrite,
                "KeepBoth" => OffloadConflictAction.KeepBothRenameExisting,
                "Skip" => OffloadConflictAction.Skip,
                _ => OffloadConflictAction.Unresolved
            };
            foreach (var item in OffloadConflictItems.Where(c => c.IsChecked))
                item.SelectedAction = action;
            OnPropertyChanged(nameof(ConflictResolutionCounterText));
            OnPropertyChanged(nameof(AreAllConflictsResolved));
        }

        [RelayCommand]
        private void ApplyConflictDecisionsAndStart()
        {
            if (!AreAllConflictsResolved) return;
            var decisions = new Dictionary<string, OffloadConflictAction>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in OffloadConflictItems)
                decisions[c.TargetRelativePath] = c.SelectedAction;

            IsConflictResolverOpen = false;
            var req = BuildCurrentOffloadRequest();
            req.VerificationTiming = OffloadVerificationTiming;
            req.IgnoreHiddenFiles = OffloadIgnoreHiddenFiles;
            req.PerFileConflictDecisions = decisions;
            EnqueueResolvedOffloadRequest(req);
        }

        private void EnqueueResolvedOffloadRequest(OffloadRequest req)
        {
            RecordCameraOffloadMemory(req); // Spec C2: New camera is added to the project when offload starts!
            var job = new SyncJob
            {
                Name = req.EffectiveJobName,
                OffloadRequest = req,
                ProjectId = req.ProjectId,
                ProjectName = req.ProjectName,
                Status = SyncJobStatus.Queued
            };
            _pipelineManager.Enqueue(job);
            HasActiveTransfer = true;
            RefreshPipelineUI();
            RefreshV12JobsPanel();
            ShowGlobalStatus($"Started offload '{req.EffectiveJobName}'.");
        }

        // =========================================================================
        // v1.2 — HARDWARE DETAILS MODAL & VOLUME RECOGNITION (Board 10 / Spec C9)
        // =========================================================================
        [ObservableProperty] private bool _isHardwareDetailsOverlayOpen = false;
        [ObservableProperty] private VolumeEntity? _inspectedHardwareVolume;

        [RelayCommand]
        private void OpenHardwareDetails(VolumeEntity? vol)
        {
            if (vol == null) return;
            InspectedHardwareVolume = vol;
            IsHardwareDetailsOverlayOpen = true;
        }

        [RelayCommand] private void CloseHardwareDetails() => IsHardwareDetailsOverlayOpen = false;

        public void LinkVolumeToCameraName(VolumeEntity vol, string cameraName)
        {
            _volumeManager.LinkVolumeToCamera(vol, cameraName);
            ShowGlobalStatus($"Linked {vol.LastKnownLetter} ({vol.ShortHardwareId}) to camera '{cameraName}'.");
        }

        public void LinkVolumeToPresetId(VolumeEntity vol, ProjectOffloadPreset preset)
        {
            _volumeManager.LinkVolumeToPreset(vol, preset.PresetId);
            if (vol.CanAutoRecognize && !preset.LinkedDriveSerials.Contains(vol.EffectiveHardwareId, StringComparer.OrdinalIgnoreCase))
            {
                preset.LinkedDriveSerials.Add(vol.EffectiveHardwareId);
                PersistRealProjects();
            }
            ShowGlobalStatus($"Linked {vol.LastKnownLetter} ({vol.ShortHardwareId}) to preset '{preset.Name}'.");
        }

        [RelayCommand]
        private async Task ForgetVolumeRecognitionAsync(VolumeEntity? vol)
        {
            if (vol == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Forget drive \"{vol.DisplayName}\"?",
                $"Forget automatic recognition and linked camera/preset for {vol.LastKnownLetter} ({vol.ShortHardwareId})?",
                "Forget Drive");
            if (!ok) return;

            _volumeManager.ForgetVolumeRecognition(vol);
            ShowGlobalStatus($"Forgot automatic recognition for {vol.LastKnownLetter} ({vol.ShortHardwareId}).");
        }

        // =========================================================================
        // v1.2 — E2E PROJECT SHARING, LIVE SYNC & 3-STEP SLOT HWID WIZARD (D1–D7)
        // =========================================================================
        [ObservableProperty] private ShareSyncState _activeProjectShareSyncState = ShareSyncState.NotShared;
        [ObservableProperty] private string _shareSyncHeaderBadgeText = "Share";
        [ObservableProperty] private string _shareSyncHeaderBadgeColor = "#71717A";
        [ObservableProperty] private string _editProjectShareUrl = string.Empty;
        [ObservableProperty] private int _editProjectShareRoleIndex = 1; // 0 = Read-only, 1 = Can edit
        [ObservableProperty] private string _editProjectSharePassword = string.Empty;
        [ObservableProperty] private bool _editProjectShareLiveSync = true;
        [ObservableProperty] private int _editProjectShareIncomingPolicyIndex = 0; // 0 = Ask me first, 1 = Apply automatically
        [ObservableProperty] private bool _editProjectShareIncludeCardSerials = false;
        [ObservableProperty] private string _editProjectDeviceAlias = string.Empty;
        [ObservableProperty] private ObservableCollection<ShareDeviceEntry> _editProjectShareDevices = new();
        [ObservableProperty] private ObservableCollection<ProjectCameraMemory> _editProjectCameras = new();
        [ObservableProperty] private ObservableCollection<ProjectOffloadPreset> _editProjectDiffPresets = new();
        [ObservableProperty] private bool _isEditingExistingProject = false;

        /// <summary>
        /// Resets or loads all v1.2 editor tabs (Cameras &amp; Presets, Verification Mode, Sharing)
        /// so creating a New Project ALWAYS starts with a 100% blank configuration and zero live sync!
        /// </summary>
        public void SyncProjectEditorV12State(DitProject? existingProject)
        {
            EditProjectCameras.Clear();
            EditProjectDiffPresets.Clear();
            EditProjectShareDevices.Clear();
            EditProjectSharePassword = string.Empty;

            if (existingProject == null)
            {
                IsEditingExistingProject = false;
                EditProjectShareUrl = string.Empty;
                EditProjectShareRoleIndex = 1;
                EditProjectShareLiveSync = false;
                EditProjectShareIncomingPolicyIndex = 0;
                EditProjectShareIncludeCardSerials = false;
                OffloadVerificationTiming = OffloadVerificationTiming.AtEndOfTransfer;
                OffloadSkipExistingVerified = true;
                OffloadIgnoreHiddenFiles = true;
            }
            else
            {
                IsEditingExistingProject = true;
                foreach (var c in existingProject.CameraMemories) EditProjectCameras.Add(c);
                foreach (var p in existingProject.DiffPresets) EditProjectDiffPresets.Add(p);

                OffloadVerificationTiming = existingProject.OffloadVerifyTiming;
                OffloadSkipExistingVerified = existingProject.OffloadSkipExistingVerified;
                OffloadIgnoreHiddenFiles = existingProject.OffloadIgnoreHiddenFiles;

                if (existingProject.ShareState != null && !string.IsNullOrWhiteSpace(existingProject.ShareState.ShareId))
                {
                    var savedKey = _stateManager.LoadShareProjectKey(existingProject.ShareState.ShareId);
                    EditProjectShareUrl = savedKey != null
                        ? ProjectShareCrypto.BuildShareUrl(existingProject.ShareState.ServerBaseUrl, existingProject.ShareState.ShareId, savedKey)
                        : $"{existingProject.ShareState.ServerBaseUrl.TrimEnd('/')}/p/{existingProject.ShareState.ShareId}";
                    EditProjectShareRoleIndex = existingProject.ShareState.DefaultImportRole == ShareRole.ReadOnly ? 0 : 1;
                    EditProjectShareLiveSync = existingProject.ShareState.LiveSyncEnabled;
                    EditProjectShareIncomingPolicyIndex = existingProject.ShareState.IncomingPolicy == ShareIncomingPolicy.ApplyAutomatically ? 1 : 0;
                    EditProjectShareIncludeCardSerials = existingProject.ShareState.IncludeOwnCardSerialsInPresets;
                }
                else
                {
                    EditProjectShareUrl = string.Empty;
                    EditProjectShareRoleIndex = 1;
                    EditProjectShareLiveSync = false;
                    EditProjectShareIncomingPolicyIndex = 0;
                    EditProjectShareIncludeCardSerials = false;
                }
            }

            OnPropertyChanged(nameof(IsOffloadVerifyAtEnd));
            OnPropertyChanged(nameof(IsOffloadVerifyPerClip));
            OnPropertyChanged(nameof(OffloadVerifyTimingChipText));
        }

        [RelayCommand]
        private void DuplicateActiveProject()
        {
            var duplicated = DuplicateProjectInternal(ActiveProject);
            if (duplicated == null) return;
            IsProjectPanelOpen = false;
            ShowGlobalStatus($"Duplicated project as '{duplicated.Name}' (fresh Project ID, sharing/live sync detached).");
        }

        public DitProject? DuplicateEditingProject()
        {
            var src = !string.IsNullOrEmpty(_editingProjectId)
                ? Projects.FirstOrDefault(p => string.Equals(p.ProjectId, _editingProjectId, StringComparison.OrdinalIgnoreCase))
                : ActiveProject;
            return DuplicateProjectInternal(src);
        }

        private DitProject? DuplicateProjectInternal(DitProject? source)
        {
            if (source == null || IsNoProject(source)) return null;

            string baseName = $"{source.Name.Trim()} (Copy)";
            string uniqueName = baseName;
            int copyIdx = 2;
            while (Projects.Any(p => string.Equals(p.Name, uniqueName, StringComparison.OrdinalIgnoreCase)))
            {
                uniqueName = $"{source.Name.Trim()} (Copy {copyIdx++})";
            }

            // Deep-clone configuration via JSON, then assign a brand-new ProjectId, fresh roll counters,
            // and explicitly clear ShareState so the duplicate NEVER syncs into the original project!
            string rawJson = JsonSerializer.Serialize(source);
            var clone = JsonSerializer.Deserialize<DitProject>(rawJson);
            if (clone == null) return null;

            clone.ProjectId = Guid.NewGuid().ToString();
            clone.Name = uniqueName;
            clone.ShareState = null; // NEVER inherit live sync / share link from original!
            foreach (var cam in clone.CameraMemories)
            {
                cam.LastRollLabel = "000";
                cam.UsesLastCompletedRollSemantics = true;
            }
            foreach (var slot in clone.BackupSlots)
            {
                slot.SlotId = Guid.NewGuid().ToString("N");
                slot.HardwareIdHistory.Clear();
            }

            Projects.Add(clone);
            PersistRealProjects();
            ActiveProject = clone;
            ShowProfilesBanner($"Duplicated '{source.Name}' → '{clone.Name}' (blank share state, fresh roll counters).");
            return clone;
        }

        // Import Shared Project Modal (Board 09)
        [ObservableProperty] private bool _isImportShareOverlayOpen = false;
        [ObservableProperty] private string _importShareUrlText = string.Empty;
        [ObservableProperty] private string _importSharePasswordText = string.Empty;
        [ObservableProperty] private bool _importShareKeepInSync = true;
        [ObservableProperty] private string _importShareStatusMessage = string.Empty;

        // 3-Step Change Shared Hardware ID Wizard (Board 13 / Spec D7)
        [ObservableProperty] private bool _isSlotHwidWizardOpen = false;
        [ObservableProperty] private int _slotHwidWizardStep = 1;
        [ObservableProperty] private string _slotHwidWizardSlotId = string.Empty;
        [ObservableProperty] private string _slotHwidWizardSlotLabel = string.Empty;
        [ObservableProperty] private string _slotHwidWizardOldId = string.Empty;
        [ObservableProperty] private string _slotHwidWizardNewId = string.Empty;
        [ObservableProperty] private string _slotHwidWizardNewLabel = string.Empty;
        [ObservableProperty] private bool _slotHwidWizardStep2Checked = false;
        [ObservableProperty] private string _slotHwidWizardTypedProjectName = string.Empty;
        [ObservableProperty] private bool _slotHwidWizardBackupChecked = false;
        [ObservableProperty] private int _slotHwidWizardCountdown = 10;
        private CancellationTokenSource? _slotHwidCountdownCts;

        public bool IsSlotHwidStep1 => SlotHwidWizardStep == 1;
        public bool IsSlotHwidStep2 => SlotHwidWizardStep == 2;
        public bool IsSlotHwidStep3 => SlotHwidWizardStep == 3;
        public bool CanConfirmSlotHwidChange =>
            SlotHwidWizardStep == 3 &&
            SlotHwidWizardCountdown <= 0 &&
            SlotHwidWizardBackupChecked &&
            ActiveProject != null &&
            string.Equals(SlotHwidWizardTypedProjectName?.Trim(), ActiveProject.Name?.Trim(), StringComparison.Ordinal) &&
            !HasAnyRunningOrQueuedWork;

        public string SlotHwidConfirmButtonText => SlotHwidWizardCountdown > 0
            ? $"Change hardware ID ({SlotHwidWizardCountdown} s)"
            : "Change hardware ID";

        partial void OnSlotHwidWizardStepChanged(int value)
        {
            OnPropertyChanged(nameof(IsSlotHwidStep1));
            OnPropertyChanged(nameof(IsSlotHwidStep2));
            OnPropertyChanged(nameof(IsSlotHwidStep3));
            OnPropertyChanged(nameof(CanConfirmSlotHwidChange));
        }

        partial void OnSlotHwidWizardTypedProjectNameChanged(string value) => OnPropertyChanged(nameof(CanConfirmSlotHwidChange));
        partial void OnSlotHwidWizardBackupCheckedChanged(bool value) => OnPropertyChanged(nameof(CanConfirmSlotHwidChange));
        partial void OnSlotHwidWizardCountdownChanged(int value)
        {
            OnPropertyChanged(nameof(SlotHwidConfirmButtonText));
            OnPropertyChanged(nameof(CanConfirmSlotHwidChange));
        }

        [RelayCommand]
        private void StartSlotHwidChangeWizard(ProjectBackupSlot? slot)
        {
            if (slot == null || ActiveProject == null) return;
            if (HasAnyRunningOrQueuedWork)
            {
                ShowGlobalStatus("Blocked: cannot change a shared hardware ID while an offload or transfer is running or queued.");
                return;
            }
            SlotHwidWizardSlotId = slot.SlotId;
            SlotHwidWizardSlotLabel = slot.Label;
            SlotHwidWizardOldId = slot.HardwareId;
            SlotHwidWizardNewId = string.Empty;
            SlotHwidWizardNewLabel = slot.Label;
            SlotHwidWizardStep2Checked = false;
            SlotHwidWizardTypedProjectName = string.Empty;
            SlotHwidWizardBackupChecked = false;
            SlotHwidWizardCountdown = 10;
            SlotHwidWizardStep = 1;
            IsSlotHwidWizardOpen = true;
        }

        [RelayCommand]
        private void SlotHwidWizardAdvance()
        {
            if (SlotHwidWizardStep == 1)
            {
                SlotHwidWizardStep = 2;
            }
            else if (SlotHwidWizardStep == 2 && SlotHwidWizardStep2Checked)
            {
                SlotHwidWizardStep = 3;
                StartSlotHwidCountdown();
            }
        }

        [RelayCommand]
        private void SlotHwidWizardBack()
        {
            _slotHwidCountdownCts?.Cancel();
            if (SlotHwidWizardStep > 1) SlotHwidWizardStep--;
        }

        [RelayCommand]
        private void CloseSlotHwidWizard()
        {
            _slotHwidCountdownCts?.Cancel();
            IsSlotHwidWizardOpen = false;
        }

        private void StartSlotHwidCountdown()
        {
            _slotHwidCountdownCts?.Cancel();
            _slotHwidCountdownCts = new CancellationTokenSource();
            var ct = _slotHwidCountdownCts.Token;
            SlotHwidWizardCountdown = 10;
            _ = Task.Run(async () =>
            {
                for (int s = 9; s >= 0; s--)
                {
                    try { await Task.Delay(1000, ct); } catch { return; }
                    int remaining = s;
                    Dispatcher.UIThread.Post(() => SlotHwidWizardCountdown = remaining);
                }
            }, ct);
        }

        [RelayCommand]
        private void ConfirmSlotHwidChange()
        {
            if (!CanConfirmSlotHwidChange || ActiveProject == null) return;
            var devId = _stateManager.LoadOrCreateDeviceIdentity().DeviceId;
            bool isOwner = ActiveProject.ShareState == null || ActiveProject.ShareState.LocalRole == ShareRole.Owner;
            var (ok, msg) = ProjectDeltaEngine.ChangeSlotHardwareId(
                ActiveProject,
                SlotHwidWizardSlotId,
                SlotHwidWizardNewId,
                SlotHwidWizardNewLabel,
                devId,
                isOwner,
                HasAnyRunningOrQueuedWork);

            if (ok)
            {
                PersistRealProjects();
                IsSlotHwidWizardOpen = false;
            }
            ShowGlobalStatus(msg);
        }

        [RelayCommand]
        private void OpenImportShareModal()
        {
            ImportShareUrlText = string.Empty;
            ImportSharePasswordText = string.Empty;
            ImportShareStatusMessage = string.Empty;
            IsImportShareOverlayOpen = true;
        }

        public void OpenImportShareWithUrl(string shareUrl)
        {
            ImportShareUrlText = shareUrl?.Trim() ?? string.Empty;
            ImportSharePasswordText = string.Empty;
            ImportShareStatusMessage = "Share link loaded — click 'Import project' to decrypt and join.";
            IsImportShareOverlayOpen = true;
        }

        [RelayCommand] private void CloseImportShareModal() => IsImportShareOverlayOpen = false;

        [RelayCommand]
        private async Task ImportSharedProjectAsync()
        {
            if (!ProjectShareCrypto.TryParseShareUrl(ImportShareUrlText, out string baseUrl, out string shareId, out byte[] linkKey))
            {
                ImportShareStatusMessage = "Invalid share link — expected https://dit.filmrausch-production.com/p/<id>#k=<key>.";
                return;
            }

            byte[] effectiveKey = string.IsNullOrWhiteSpace(ImportSharePasswordText)
                ? linkKey
                : ProjectShareCrypto.DerivePasswordWrappedKey(linkKey, ImportSharePasswordText, shareId);

            var identity = _stateManager.LoadOrCreateDeviceIdentity();
            ImportShareStatusMessage = "Registering device and fetching encrypted snapshot...";

            using var client = new ProjectShareClient(identity, baseUrl);
            var reg = await client.RegisterDeviceAsync(AppVersionDisplay);
            if (!reg.Success)
            {
                ImportShareStatusMessage = $"Server unreachable ({reg.ErrorCode}): {reg.ErrorMessage}";
                return;
            }

            var snap = await client.FetchSnapshotAsync(shareId);
            if (!snap.Success || snap.Data == null)
            {
                ImportShareStatusMessage = $"Could not fetch project ({snap.ErrorCode}): {snap.ErrorMessage}";
                return;
            }

            SharedProjectPayload? payload;
            try
            {
                byte[] plain = ProjectShareCrypto.DecryptEnvelope(snap.Data.Snapshot, effectiveKey, snap.Data.ProjectId, snap.Data.SnapshotVersion);
                payload = JsonSerializer.Deserialize<SharedProjectPayload>(plain);
                if (payload == null) throw new InvalidOperationException("Empty payload.");
            }
            catch
            {
                ImportShareStatusMessage = "Decryption failed — check that the full link (including #k=...) and optional password are correct.";
                return;
            }

            var existing = Projects.FirstOrDefault(p => string.Equals(p.ProjectId, payload.ProjectId, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new DitProject { ProjectId = payload.ProjectId, Name = payload.Name };
                Projects.Add(existing);
            }

            ProjectDeltaEngine.ApplySharedPayloadToProject(existing, payload, allowConfirmedSlotHwidUpdate: false);
            existing.ShareState = new ProjectShareState
            {
                ShareId = shareId,
                ServerBaseUrl = baseUrl,
                CurrentVersion = snap.Data.Version,
                KeyEpoch = snap.Data.KeyEpoch,
                LocalRole = snap.Data.Role switch { "owner" => ShareRole.Owner, "editor" => ShareRole.Editor, _ => ShareRole.ReadOnly },
                LiveSyncEnabled = ImportShareKeepInSync,
                LastSyncedUtc = DateTime.UtcNow
            };
            _stateManager.SaveShareProjectKey(shareId, effectiveKey);
            PersistRealProjects();
            ActiveProject = existing;
            UpdateShareSyncHeaderBadge(ShareSyncState.Live);
            IsImportShareOverlayOpen = false;
            ShowGlobalStatus($"Imported encrypted project '{existing.Name}' (v{snap.Data.Version}). Locked backup slot IDs & higher local rolls preserved.");
        }

        // --- CHANGES IN vN UPDATE & CONFLICT REVIEW MODAL (Board 12 / Spec D4) ---
        [ObservableProperty] private bool _isSyncUpdateReviewOpen = false;
        [ObservableProperty] private string _syncUpdateReviewHeader = string.Empty;
        [ObservableProperty] private ObservableCollection<ProjectFieldChange> _pendingSyncChanges = new();
        [ObservableProperty] private ObservableCollection<ProjectSyncConflict> _pendingSyncConflicts = new();
        private SharedProjectPayload? _pendingRemoteMergedPayload;

        public void OpenSyncUpdateReview(int newVersion, ProjectMergeResult mergeResult)
        {
            PendingSyncChanges.Clear();
            foreach (var ch in mergeResult.AppliedChanges) PendingSyncChanges.Add(ch);
            PendingSyncConflicts.Clear();
            foreach (var cf in mergeResult.Conflicts) PendingSyncConflicts.Add(cf);
            _pendingRemoteMergedPayload = mergeResult.MergedPayload;
            SyncUpdateReviewHeader = $"CHANGES IN v{newVersion} — {PendingSyncChanges.Count} change(s), {PendingSyncConflicts.Count} conflict(s)";
            IsSyncUpdateReviewOpen = true;
        }

        [RelayCommand] private void DismissSyncUpdateReview() => IsSyncUpdateReviewOpen = false;

        [RelayCommand]
        private void ApplyPendingSyncReview()
        {
            if (ActiveProject == null || _pendingRemoteMergedPayload == null) return;
            if (HasAnyRunningOrQueuedWork)
            {
                ShowGlobalStatus("Update queued — cannot apply shared project changes while an offload is running.");
                return;
            }
            bool allowSlotChange = PendingSyncChanges.Any(c => c.IsSlotHardwareIdChange);
            ProjectDeltaEngine.ApplySharedPayloadToProject(ActiveProject, _pendingRemoteMergedPayload, allowConfirmedSlotHwidUpdate: allowSlotChange);
            PersistRealProjects();
            IsSyncUpdateReviewOpen = false;
            UpdateShareSyncHeaderBadge(ShareSyncState.Live);
            ShowGlobalStatus("Applied shared project changes cleanly.");
        }

        [RelayCommand]
        private async Task CreateProjectShareLinkAsync()
        {
            if (ActiveProject == null || IsNoProject(ActiveProject)) return;
            var identity = _stateManager.LoadOrCreateDeviceIdentity();
            if (!string.IsNullOrWhiteSpace(EditProjectDeviceAlias))
            {
                identity.DeviceAlias = EditProjectDeviceAlias.Trim();
                _stateManager.SaveDeviceIdentity(identity);
            }

            byte[] linkKey = ProjectShareCrypto.GenerateRandomProjectKey();
            var payload = ProjectDeltaEngine.ExtractSharedPayload(ActiveProject, EditProjectShareIncludeCardSerials);
            payload.DeviceAliases[identity.DeviceId] = identity.DeviceAlias;
            byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(payload);

            using var client = new ProjectShareClient(identity);
            var reg = await client.RegisterDeviceAsync(AppVersionDisplay);
            if (!reg.Success)
            {
                ShowGlobalStatus($"Could not reach sharing server ({reg.ErrorCode}): {reg.ErrorMessage}");
                return;
            }

            string roleStr = EditProjectShareRoleIndex == 0 ? "readonly" : "editor";
            // Initial envelope uses temporary shareId placeholder for creation, or server-returned shareId on snapshot
            var env = ProjectShareCrypto.EncryptEnvelope(plainBytes, linkKey, ActiveProject.ProjectId, version: 1, keyEpoch: 1);
            var created = await client.CreateShareAsync(ActiveProject.ProjectId, roleStr, !string.IsNullOrWhiteSpace(EditProjectSharePassword), null, env);
            if (!created.Success || created.Data == null)
            {
                ShowGlobalStatus($"Failed to create share ({created.ErrorCode}): {created.ErrorMessage}");
                return;
            }

            _stateManager.SaveShareProjectKey(created.Data.ShareId, linkKey);
            ActiveProject.ShareState = new ProjectShareState
            {
                ShareId = created.Data.ShareId,
                CurrentVersion = created.Data.Version,
                KeyEpoch = created.Data.KeyEpoch,
                LocalRole = ShareRole.Owner,
                DefaultImportRole = EditProjectShareRoleIndex == 0 ? ShareRole.ReadOnly : ShareRole.Editor,
                HasExtraPassword = !string.IsNullOrWhiteSpace(EditProjectSharePassword),
                LiveSyncEnabled = EditProjectShareLiveSync,
                IncomingPolicy = EditProjectShareIncomingPolicyIndex == 1 ? ShareIncomingPolicy.ApplyAutomatically : ShareIncomingPolicy.AskMeFirst,
                IncludeOwnCardSerialsInPresets = EditProjectShareIncludeCardSerials,
                LastSyncedUtc = DateTime.UtcNow
            };
            ActiveProject.ShareState.DeviceAliases[identity.DeviceId] = identity.DeviceAlias;
            PersistRealProjects();

            EditProjectShareUrl = ProjectShareCrypto.BuildShareUrl(ActiveProject.ShareState.ServerBaseUrl, created.Data.ShareId, linkKey);
            UpdateShareSyncHeaderBadge(ShareSyncState.Live);
            ShowGlobalStatus("End-to-end encrypted share link created! Key stays in URL #fragment.");
        }

        public void UpdateShareSyncHeaderBadge(ShareSyncState state, int? waitingVersion = null)
        {
            ActiveProjectShareSyncState = state;
            (ShareSyncHeaderBadgeText, ShareSyncHeaderBadgeColor) = state switch
            {
                ShareSyncState.Live => ("⇄ Live", "#10B981"),
                ShareSyncState.Syncing => ("⇄ Syncing…", "#93C5FD"),
                ShareSyncState.UpdateWaiting => ($"⇄ v{waitingVersion ?? 0} waiting", "#38BDF8"),
                ShareSyncState.Conflict => ("⇄ Conflict", "#EF4444"),
                ShareSyncState.Offline => ("⇄ Offline", "#71717A"),
                ShareSyncState.NotVerified => ("⇄ Not verified", "#EF4444"),
                _ => ("Share", "#71717A")
            };
        }
    }
}
