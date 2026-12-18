using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.Media;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        private readonly ProxyTranscodeEngine _proxyEngine = new();
        private readonly List<ProxyWatchFolder> _allProxyWatchFolders = new();
        private System.Timers.Timer? _proxyWatchTimer;
        private string? _editingProxyFolderId;

        [ObservableProperty] private bool _isProxyViewVisible = false;

        public ObservableCollection<ProxyWatchFolder> ProxyWatchFolders { get; } = new();
        public ObservableCollection<ProxyJobItem> ProxyJobQueue { get; } = new();

        public bool HasNoProxyWatchFolders => ProxyWatchFolders.Count == 0;
        public bool HasNoProxyJobs => ProxyJobQueue.Count == 0;

        // Decoder status pills
        [ObservableProperty] private string _proxyFfmpegBadge = "ffmpeg: Checking...";
        [ObservableProperty] private string _proxyFfmpegBadgeColor = "#71717A";
        [ObservableProperty] private string _proxyGpuBadge = "GPU: Checking...";
        [ObservableProperty] private string _proxyGpuBadgeColor = "#71717A";
        [ObservableProperty] private string _proxyBrawBadge = "BRAW: Checking...";
        [ObservableProperty] private string _proxyBrawBadgeColor = "#71717A";
        [ObservableProperty] private string _proxyArriRedBadge = "ARRI/RED: Optional";

        // Queue summary & pause (PAUSED by default so card offloads run at full speed)
        [ObservableProperty] private string _proxyQueueSummary = "PAUSED • 0 encoding • 0 queued • 0 completed";
        [ObservableProperty] private bool _isProxyPaused = true;
        [ObservableProperty] private string _proxyPauseButtonText = "Resume Queue";

        // --- OFFLOAD TAB: ONE-BUTTON AUTO-PROXY CONFIGURATION ---
        [ObservableProperty] private bool _isOffloadAutoProxyDrawerOpen = false;
        [ObservableProperty] private bool _offloadAutoGenerateProxies = false;
        public string OffloadAutoProxyButtonText => OffloadAutoGenerateProxies ? "Auto-Proxy: ON" : "Auto-Proxy: OFF";
        public string OffloadAutoProxyButtonBorder => OffloadAutoGenerateProxies ? "#10B981" : "#2A2A2A";
        public string OffloadAutoProxyButtonForeground => OffloadAutoGenerateProxies ? "#10B981" : "#E8ECEF";

        [ObservableProperty] private string _selectedOffloadProxyTargetModeOption = "All Backup Drives (<Target>\\...\\Proxy\\)";
        public string[] OffloadProxyTargetModeOptions { get; } =
        {
            "All Backup Drives (<Target>\\...\\Proxy\\)",
            "Selected Backup Drives Only",
            "Custom Proxy Location (Mirrored — Originals Untouched)"
        };
        [ObservableProperty] private bool _isOffloadProxySelectedBackupsMode = false;
        [ObservableProperty] private bool _isOffloadProxyCustomLocationMode = false;
        public ObservableCollection<OffloadProxyTargetOption> OffloadProxyTargetChoices { get; } = new();

        [ObservableProperty] private string _offloadAutoProxyCustomLocationRoot = string.Empty;
        [ObservableProperty] private bool _offloadAutoProxyIncludeSubfolder = true;
        [ObservableProperty] private string _selectedOffloadProxyCodecOption = "H.264 1080p Editorial (.mp4)";
        [ObservableProperty] private string _selectedOffloadProxyResolutionOption = "1080p (1920x1080)";
        [ObservableProperty] private int _offloadAutoProxyBitrateMbps = 8;
        [ObservableProperty] private bool _offloadAutoProxyUseGpu = true;
        [ObservableProperty] private string _offloadAutoProxyLutPath = string.Empty;
        [ObservableProperty] private bool _offloadAutoProxyBurnInTimecode = false;
        [ObservableProperty] private bool _offloadAutoProxyBurnInClipName = false;
        [ObservableProperty] private bool _offloadAutoProxyQueueToCloud = false;

        partial void OnOffloadAutoGenerateProxiesChanged(bool value)
        {
            OnPropertyChanged(nameof(OffloadAutoProxyButtonText));
            OnPropertyChanged(nameof(OffloadAutoProxyButtonBorder));
            OnPropertyChanged(nameof(OffloadAutoProxyButtonForeground));
        }

        partial void OnSelectedOffloadProxyTargetModeOptionChanged(string value)
        {
            IsOffloadProxySelectedBackupsMode = value != null && value.StartsWith("Selected", StringComparison.OrdinalIgnoreCase);
            IsOffloadProxyCustomLocationMode = value != null && value.StartsWith("Custom", StringComparison.OrdinalIgnoreCase);
            if (IsOffloadProxySelectedBackupsMode) SyncOffloadProxyTargetChoices();
        }

        [RelayCommand]
        private void ToggleOffloadAutoProxyDrawer()
        {
            IsOffloadAutoProxyDrawerOpen = !IsOffloadAutoProxyDrawerOpen;
            if (IsOffloadAutoProxyDrawerOpen)
            {
                IsOffloadSettingsDrawerOpen = false;
                SyncOffloadProxyTargetChoices();
            }
        }

        private void SyncOffloadProxyTargetChoices()
        {
            var prevStates = OffloadProxyTargetChoices.ToDictionary(x => x.RootPath, x => x.IsSelected, StringComparer.OrdinalIgnoreCase);
            OffloadProxyTargetChoices.Clear();
            foreach (var root in OffloadDestinationRoots)
            {
                bool isChecked = !prevStates.TryGetValue(root, out bool saved) || saved;
                OffloadProxyTargetChoices.Add(new OffloadProxyTargetOption { RootPath = root, IsSelected = isChecked });
            }
        }

        private void PopulateOffloadRequestAutoProxy(OffloadRequest req)
        {
            req.AutoGenerateProxies = OffloadAutoGenerateProxies;
            if (!OffloadAutoGenerateProxies) return;

            req.AutoProxyTargetMode = IsOffloadProxyCustomLocationMode
                ? OffloadProxyTargetMode.CustomLocation
                : (IsOffloadProxySelectedBackupsMode ? OffloadProxyTargetMode.SelectedBackups : OffloadProxyTargetMode.AllBackups);

            req.AutoProxySelectedDestinationRoots = OffloadProxyTargetChoices
                .Where(c => c.IsSelected)
                .Select(c => c.RootPath)
                .ToList();
            req.AutoProxyCustomLocationRoot = OffloadAutoProxyCustomLocationRoot.Trim();
            req.AutoProxyIncludeProxySubfolder = OffloadAutoProxyIncludeSubfolder;
            req.AutoProxyCodecPreset = OptionToCodec(SelectedOffloadProxyCodecOption);
            req.AutoProxyResolutionMode = OptionToResolution(SelectedOffloadProxyResolutionOption);
            req.AutoProxyBitrateMbps = Math.Clamp(OffloadAutoProxyBitrateMbps, 1, 100);
            req.AutoProxyUseGpu = OffloadAutoProxyUseGpu;
            req.AutoProxyLutPath = OffloadAutoProxyLutPath.Trim();
            req.AutoProxyBurnInTimecode = OffloadAutoProxyBurnInTimecode;
            req.AutoProxyBurnInClipName = OffloadAutoProxyBurnInClipName;
            req.AutoProxyQueueToCloud = OffloadAutoProxyQueueToCloud;
        }

        private void EnqueuePostOffloadProxies(OffloadRequest req)
        {
            if (!req.AutoGenerateProxies || req.DestinationRoots.Count == 0) return;

            string resolvedSubPath = OffloadTokenResolver.ResolveRelativePath(req);
            string primaryOffloadFolder = Path.Combine(req.DestinationRoots[0], resolvedSubPath);
            if (!Directory.Exists(primaryOffloadFolder)) return;

            var settingsTemplate = new ProxyWatchFolder
            {
                Id = $"offload_{req.RollLabel}",
                Name = req.EffectiveJobName,
                ProjectId = req.ProjectId,
                SourceFolderPath = primaryOffloadFolder,
                CodecPreset = req.AutoProxyCodecPreset,
                ResolutionMode = req.AutoProxyResolutionMode,
                BitrateMbps = req.AutoProxyBitrateMbps,
                UseHardwareAcceleration = req.AutoProxyUseGpu,
                LutCubePath = req.AutoProxyLutPath,
                BurnInTimecode = req.AutoProxyBurnInTimecode,
                BurnInClipName = req.AutoProxyBurnInClipName,
                AutoQueueToCloudDelivery = req.AutoProxyQueueToCloud,
                OutputMode = req.AutoProxyTargetMode == OffloadProxyTargetMode.CustomLocation
                    ? ProxyOutputLocationMode.DedicatedProxyRootMirrored
                    : ProxyOutputLocationMode.BesideOriginalsProxySubfolder,
                CustomOutputRoot = req.AutoProxyCustomLocationRoot,
                IncludeProxySubfolderInMirror = req.AutoProxyIncludeProxySubfolder
            };

            string ext = ProxyWatchFolder.GetOutputExtension(req.AutoProxyCodecPreset);
            var targetRoots = req.AutoProxyTargetMode switch
            {
                OffloadProxyTargetMode.SelectedBackups => req.DestinationRoots
                    .Where(r => req.AutoProxySelectedDestinationRoots.Any(s => string.Equals(s, r, StringComparison.OrdinalIgnoreCase)))
                    .ToList(),
                OffloadProxyTargetMode.AllBackups => req.DestinationRoots.ToList(),
                _ => new List<string>()
            };

            int queuedCount = 0;
            foreach (var clipPath in Directory.EnumerateFiles(primaryOffloadFolder, "*", SearchOption.AllDirectories))
            {
                if (!ProxyTranscodeEngine.IsSupportedVideoFile(clipPath)) continue;
                string? parentName = Path.GetFileName(Path.GetDirectoryName(clipPath));
                if (string.Equals(parentName, "Proxy", StringComparison.OrdinalIgnoreCase)) continue;

                string relToRoll = Path.GetRelativePath(primaryOffloadFolder, clipPath);
                string relDir = Path.GetDirectoryName(relToRoll) ?? string.Empty;
                string proxyFileName = Path.GetFileNameWithoutExtension(clipPath) + ext;

                if (req.AutoProxyTargetMode == OffloadProxyTargetMode.CustomLocation &&
                    !string.IsNullOrWhiteSpace(req.AutoProxyCustomLocationRoot))
                {
                    string customBase = Path.Combine(Path.GetFullPath(req.AutoProxyCustomLocationRoot), resolvedSubPath);
                    string outDir = string.IsNullOrEmpty(relDir) ? customBase : Path.Combine(customBase, relDir);
                    if (req.AutoProxyIncludeProxySubfolder) outDir = Path.Combine(outDir, "Proxy");
                    string customOut = Path.Combine(outDir, proxyFileName);

                    if (_proxyEngine.TryEnqueueClip(clipPath, settingsTemplate, primaryOffloadFolder, explicitOutputPath: customOut) != null)
                        queuedCount++;
                }
                else
                {
                    if (targetRoots.Count == 0) continue;
                    var outputs = targetRoots.Select(root =>
                    {
                        string rollDir = Path.Combine(root, resolvedSubPath);
                        string clipDir = string.IsNullOrEmpty(relDir) ? rollDir : Path.Combine(rollDir, relDir);
                        return Path.Combine(clipDir, "Proxy", proxyFileName);
                    }).ToList();

                    string primaryOut = outputs[0];
                    var mirrors = outputs.Skip(1).ToList();
                    if (_proxyEngine.TryEnqueueClip(clipPath, settingsTemplate, primaryOffloadFolder, explicitOutputPath: primaryOut, additionalMirrorOutputs: mirrors) != null)
                        queuedCount++;
                }
            }

            if (queuedCount > 0)
            {
                string pausedNote = _proxyEngine.IsPaused ? " (queue paused — click 'Resume Queue' in Proxy Generator to render)" : string.Empty;
                string cloudNote = req.AutoProxyQueueToCloud ? " + Auto-Cloud Delivery" : string.Empty;
                Dispatcher.UIThread.Post(() =>
                    ShowGlobalStatus($"Auto-Proxy: queued {queuedCount} clip(s) from '{req.EffectiveJobName}'{cloudNote}{pausedNote}."));
            }
        }

        // Inline Watch Folder Editor (zero popup windows!)
        [ObservableProperty] private bool _isProxyEditorOpen = false;
        [ObservableProperty] private string _proxyEditorTitle = "NEW PROXY WATCH FOLDER";
        [ObservableProperty] private string _editProxyName = "Dailies Proxies";
        [ObservableProperty] private string _editProxySourceFolder = string.Empty;
        [ObservableProperty] private string _selectedProxyScopeOption = "Link to Active Project";
        public string[] ProxyScopeOptions { get; } = { "Link to Active Project", "Global (All Projects)" };

        // Upfront Output Location Mode (Beside Originals vs Dedicated Mirrored Root)
        [ObservableProperty] private string _selectedProxyOutputModeOption = "Beside Originals (<ClipFolder>\\Proxy\\)";
        public string[] ProxyOutputModeOptions { get; } =
        {
            "Beside Originals (<ClipFolder>\\Proxy\\)",
            "Dedicated Proxy Location (Mirrored Structure — Originals Untouched)"
        };
        [ObservableProperty] private bool _isEditProxyDedicatedOutput = false;
        [ObservableProperty] private string _editProxyCustomOutputRoot = string.Empty;
        [ObservableProperty] private bool _editProxyIncludeProxySubfolderInMirror = true;

        // Preset & Resolution & Options
        [ObservableProperty] private string _selectedProxyCodecOption = "H.264 1080p Editorial (.mp4)";
        public string[] ProxyCodecOptions { get; } =
        {
            "H.264 1080p Editorial (.mp4)",
            "H.265 Compact HEVC (.mp4)",
            "Apple ProRes 422 Proxy (.mov)",
            "Avid DNxHR LB (.mov)"
        };

        [ObservableProperty] private string _selectedProxyResolutionOption = "1080p (1920x1080)";
        public string[] ProxyResolutionOptions { get; } =
        {
            "1080p (1920x1080)",
            "720p (1280x720)",
            "Half Source Resolution",
            "Quarter Source Resolution"
        };

        [ObservableProperty] private int _editProxyBitrateMbps = 8;
        [ObservableProperty] private bool _editProxyUseGpu = true;
        [ObservableProperty] private string _editProxyLutPath = string.Empty;
        [ObservableProperty] private bool _editProxyBurnInTimecode = false;
        [ObservableProperty] private bool _editProxyBurnInClipName = false;
        [ObservableProperty] private bool _editProxyAutoWatch = true;
        [ObservableProperty] private bool _editProxyAutoQueueToCloud = false;

        [ObservableProperty] private string _proxyValidationError = string.Empty;
        [ObservableProperty] private bool _hasProxyValidationError = false;

        // Quick-Drop One-Off Settings (used when dropping files/folders directly onto the Proxy Dropzone)
        [ObservableProperty] private string _quickProxyOutputModeOption = "Beside Originals (<ClipFolder>\\Proxy\\)";
        [ObservableProperty] private bool _isQuickProxyDedicatedOutput = false;
        [ObservableProperty] private string _quickProxyCustomOutputRoot = string.Empty;
        [ObservableProperty] private bool _quickProxyIncludeProxySubfolder = true;
        [ObservableProperty] private string _quickProxyCodecOption = "H.264 1080p Editorial (.mp4)";

        // Inline Delete Proxies confirmation
        [ObservableProperty] private bool _hasDeleteProxiesConfirm = false;
        [ObservableProperty] private string _deleteProxiesConfirmText = string.Empty;
        private ProxyWatchFolder? _pendingDeleteProxiesFolder;

        partial void OnSelectedProxyOutputModeOptionChanged(string value)
        {
            IsEditProxyDedicatedOutput = value != null && value.StartsWith("Dedicated", StringComparison.OrdinalIgnoreCase);
        }

        partial void OnQuickProxyOutputModeOptionChanged(string value)
        {
            IsQuickProxyDedicatedOutput = value != null && value.StartsWith("Dedicated", StringComparison.OrdinalIgnoreCase);
        }

        private void InitializeProxyGenerator()
        {
            _proxyEngine.JobEnqueued += job =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    ProxyJobQueue.Insert(0, job);
                    OnPropertyChanged(nameof(HasNoProxyJobs));
                    UpdateProxyQueueSummary();
                });
            };

            _proxyEngine.JobCompleted += job =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    UpdateProxyQueueSummary();
                    if (job.Status == ProxyJobStatus.Completed && job.SettingsSnapshot.AutoQueueToCloudDelivery)
                    {
                        AutoQueueCompletedProxyToCloud(job);
                    }
                });
            };

            _proxyEngine.LogMessage += msg =>
            {
                Console.WriteLine(msg);
            };

            _allProxyWatchFolders.Clear();
            _allProxyWatchFolders.AddRange(_stateManager.LoadProxyWatchFolders());
            RefreshVisibleProxyWatchFolders();
            OffloadDestinationRoots.CollectionChanged += (_, _) => SyncOffloadProxyTargetChoices();
            SyncOffloadProxyTargetChoices();

            // Probe decoders/GPU off the UI thread so startup stays snappy
            _ = Task.Run(() =>
            {
                var caps = _proxyEngine.DetectCapabilities();
                Dispatcher.UIThread.Post(() => ApplyProxyCapabilities(caps));
            });

            // Background Watch Folder polling every 12 seconds (active-write safe)
            _proxyWatchTimer = new System.Timers.Timer(12_000) { AutoReset = true };
            _proxyWatchTimer.Elapsed += (_, _) => ScanEnabledProxyWatchFoldersBackground();
            _proxyWatchTimer.Start();
        }

        private void ApplyProxyCapabilities(ProxyDecoderCapabilities caps)
        {
            ProxyFfmpegBadge = caps.HasFfmpeg ? "ffmpeg: Ready" : "ffmpeg: Missing";
            ProxyFfmpegBadgeColor = caps.HasFfmpeg ? "#10B981" : "#EF4444";

            ProxyGpuBadge = $"Encoder: {caps.GpuSummary}";
            ProxyGpuBadgeColor = !string.IsNullOrEmpty(caps.PreferredH264GpuEncoder) ? "#10B981" : "#9EC3E8";

            ProxyBrawBadge = caps.HasBrawDll ? "BRAW: Ready (Native)" : "BRAW: Not Found";
            ProxyBrawBadgeColor = caps.HasBrawDll ? "#10B981" : "#71717A";

            var extras = new List<string>();
            if (caps.HasArriArtCmd) extras.Add("ARRI art-cmd");
            if (caps.HasRedline) extras.Add("REDline");
            ProxyArriRedBadge = extras.Count > 0 ? $"RAW CLIs: {string.Join(", ", extras)}" : "ARRI/RED CLI: Optional";
        }

        private void RefreshVisibleProxyWatchFolders()
        {
            ProxyWatchFolders.Clear();
            string? activeId = HasRealActiveProject ? ActiveProject?.ProjectId : null;
            foreach (var wf in _allProxyWatchFolders)
            {
                if (string.IsNullOrWhiteSpace(wf.ProjectId) ||
                    (activeId != null && string.Equals(wf.ProjectId, activeId, StringComparison.OrdinalIgnoreCase)))
                {
                    ProxyWatchFolders.Add(wf);
                }
            }
            OnPropertyChanged(nameof(HasNoProxyWatchFolders));
        }

        private void ScanEnabledProxyWatchFoldersBackground()
        {
            if (_proxyEngine.IsPaused) return;
            List<ProxyWatchFolder> activeFolders;
            lock (_allProxyWatchFolders)
            {
                activeFolders = _allProxyWatchFolders.Where(f => f.AutoWatch && f.IsSourceOnline).ToList();
            }

            foreach (var folder in activeFolders)
            {
                try { _proxyEngine.ScanAndEnqueueWatchFolder(folder); } catch { }
            }
        }

        private void AutoQueueCompletedProxyToCloud(ProxyJobItem job)
        {
            if (string.IsNullOrWhiteSpace(job.OutputPath) || !File.Exists(job.OutputPath))
                return;

            var enabledTargets = CloudTargets.Where(t => t.IsEnabled && t.IncludeProxies).ToList();
            if (enabledTargets.Count == 0) return;

            var fi = new FileInfo(job.OutputPath);
            string daySub = HasRealActiveProject && ActiveProject != null
                ? $"{ActiveProject.Name}/Day{ActiveProject.ShootDayNumber:D2}/Proxies"
                : "Proxies";

            foreach (var target in enabledTargets)
            {
                var item = new CloudUploadItem
                {
                    TargetId = target.TargetId,
                    TargetName = target.Name,
                    ProjectId = HasRealActiveProject ? (ActiveProject?.ProjectId ?? string.Empty) : string.Empty,
                    SourceFilePath = job.OutputPath,
                    RelativeTargetKey = $"{daySub}/{fi.Name}",
                    FileName = fi.Name,
                    SizeBytes = fi.Length,
                    Status = CloudUploadStatus.Queued
                };
                lock (_cloudQueueLock) { CloudUploadQueue.Insert(0, item); }
            }

            PersistCloudQueue();
            UpdateCloudQueueStats();
            ShowGlobalStatus($"Auto-queued proxy '{fi.Name}' to {enabledTargets.Count} Cloud Delivery target(s).");
        }

        private void UpdateProxyQueueSummary()
        {
            int encoding = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Transcoding);
            int queued = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Queued);
            int done = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Completed);
            int failed = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Failed);
            string prefix = IsProxyPaused ? "PAUSED • " : string.Empty;
            ProxyQueueSummary = $"{prefix}{encoding} encoding • {queued} queued • {done} completed" +
                                (failed > 0 ? $" • {failed} failed" : string.Empty);
        }

        [RelayCommand]
        private void StartNewProxyWatchFolder()
        {
            _editingProxyFolderId = null;
            ProxyEditorTitle = "NEW PROXY WATCH FOLDER";
            EditProxyName = HasRealActiveProject && ActiveProject != null
                ? $"{ActiveProject.Name} — Proxies"
                : "Dailies Proxies";
            EditProxySourceFolder = string.Empty;
            SelectedProxyScopeOption = HasRealActiveProject ? "Link to Active Project" : "Global (All Projects)";
            SelectedProxyOutputModeOption = ProxyOutputModeOptions[0];
            EditProxyCustomOutputRoot = string.Empty;
            EditProxyIncludeProxySubfolderInMirror = true;
            SelectedProxyCodecOption = ProxyCodecOptions[0];
            SelectedProxyResolutionOption = ProxyResolutionOptions[0];
            EditProxyBitrateMbps = 8;
            EditProxyUseGpu = true;
            EditProxyLutPath = string.Empty;
            EditProxyBurnInTimecode = false;
            EditProxyBurnInClipName = false;
            EditProxyAutoWatch = true;
            EditProxyAutoQueueToCloud = false;
            ProxyValidationError = string.Empty;
            HasProxyValidationError = false;
            IsProxyEditorOpen = true;
        }

        [RelayCommand]
        private void EditProxyWatchFolder(ProxyWatchFolder? folder)
        {
            if (folder == null) return;
            _editingProxyFolderId = folder.Id;
            ProxyEditorTitle = $"EDIT WATCH FOLDER — {folder.Name.ToUpperInvariant()}";
            EditProxyName = folder.Name;
            EditProxySourceFolder = folder.SourceFolderPath;
            SelectedProxyScopeOption = string.IsNullOrWhiteSpace(folder.ProjectId)
                ? "Global (All Projects)"
                : "Link to Active Project";
            SelectedProxyOutputModeOption = folder.OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored
                ? ProxyOutputModeOptions[1]
                : ProxyOutputModeOptions[0];
            EditProxyCustomOutputRoot = folder.CustomOutputRoot;
            EditProxyIncludeProxySubfolderInMirror = folder.IncludeProxySubfolderInMirror;
            SelectedProxyCodecOption = CodecToOption(folder.CodecPreset);
            SelectedProxyResolutionOption = ResolutionToOption(folder.ResolutionMode);
            EditProxyBitrateMbps = folder.BitrateMbps;
            EditProxyUseGpu = folder.UseHardwareAcceleration;
            EditProxyLutPath = folder.LutCubePath;
            EditProxyBurnInTimecode = folder.BurnInTimecode;
            EditProxyBurnInClipName = folder.BurnInClipName;
            EditProxyAutoWatch = folder.AutoWatch;
            EditProxyAutoQueueToCloud = folder.AutoQueueToCloudDelivery;
            ProxyValidationError = string.Empty;
            HasProxyValidationError = false;
            IsProxyEditorOpen = true;
        }

        [RelayCommand]
        private void CancelProxyEditor()
        {
            IsProxyEditorOpen = false;
            HasProxyValidationError = false;
            ProxyValidationError = string.Empty;
        }

        [RelayCommand]
        private void SaveProxyWatchFolder()
        {
            if (string.IsNullOrWhiteSpace(EditProxyName))
            {
                ProxyValidationError = "Please enter a name for this Proxy Watch Folder.";
                HasProxyValidationError = true;
                return;
            }
            if (string.IsNullOrWhiteSpace(EditProxySourceFolder) || !Directory.Exists(EditProxySourceFolder))
            {
                ProxyValidationError = "Please select an existing Source Media Folder.";
                HasProxyValidationError = true;
                return;
            }

            var outputMode = IsEditProxyDedicatedOutput
                ? ProxyOutputLocationMode.DedicatedProxyRootMirrored
                : ProxyOutputLocationMode.BesideOriginalsProxySubfolder;

            if (outputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored &&
                string.IsNullOrWhiteSpace(EditProxyCustomOutputRoot))
            {
                ProxyValidationError = "Please choose a Dedicated Proxy Location folder so proxies never live beside originals.";
                HasProxyValidationError = true;
                return;
            }

            string? projectId = SelectedProxyScopeOption.StartsWith("Link", StringComparison.OrdinalIgnoreCase) && HasRealActiveProject
                ? ActiveProject?.ProjectId
                : null;

            ProxyWatchFolder? target = _editingProxyFolderId != null
                ? _allProxyWatchFolders.FirstOrDefault(f => f.Id == _editingProxyFolderId)
                : null;

            if (target == null)
            {
                target = new ProxyWatchFolder();
                lock (_allProxyWatchFolders) { _allProxyWatchFolders.Add(target); }
            }

            target.Name = EditProxyName.Trim();
            target.ProjectId = projectId;
            target.SourceFolderPath = EditProxySourceFolder.Trim();
            target.OutputMode = outputMode;
            target.CustomOutputRoot = EditProxyCustomOutputRoot.Trim();
            target.IncludeProxySubfolderInMirror = EditProxyIncludeProxySubfolderInMirror;
            target.CodecPreset = OptionToCodec(SelectedProxyCodecOption);
            target.ResolutionMode = OptionToResolution(SelectedProxyResolutionOption);
            target.BitrateMbps = Math.Clamp(EditProxyBitrateMbps, 1, 100);
            target.UseHardwareAcceleration = EditProxyUseGpu;
            target.LutCubePath = EditProxyLutPath.Trim();
            target.BurnInTimecode = EditProxyBurnInTimecode;
            target.BurnInClipName = EditProxyBurnInClipName;
            target.AutoWatch = EditProxyAutoWatch;
            target.AutoQueueToCloudDelivery = EditProxyAutoQueueToCloud;

            _stateManager.SaveProxyWatchFolders(_allProxyWatchFolders);
            RefreshVisibleProxyWatchFolders();
            IsProxyEditorOpen = false;
            HasProxyValidationError = false;

            if (target.AutoWatch)
            {
                _ = Task.Run(() => _proxyEngine.ScanAndEnqueueWatchFolder(target));
            }
            ShowGlobalStatus($"Saved Proxy Watch Folder '{target.Name}' ({target.OutputSummary}).");
        }

        [RelayCommand]
        private void ToggleProxyAutoWatch(ProxyWatchFolder? folder)
        {
            if (folder == null) return;
            folder.AutoWatch = !folder.AutoWatch;
            _stateManager.SaveProxyWatchFolders(_allProxyWatchFolders);
            RefreshVisibleProxyWatchFolders();
            if (folder.AutoWatch)
            {
                _ = Task.Run(() => _proxyEngine.ScanAndEnqueueWatchFolder(folder));
                ShowGlobalStatus($"Auto-Watch enabled for '{folder.Name}' — scanning for new clips...");
            }
            else
            {
                ShowGlobalStatus($"Auto-Watch paused for '{folder.Name}'.");
            }
        }

        [RelayCommand]
        private void ScanProxyWatchFolderNow(ProxyWatchFolder? folder)
        {
            if (folder == null) return;
            if (!folder.IsSourceOnline)
            {
                ShowGlobalStatus($"Source folder is offline: {folder.SourceFolderPath}");
                return;
            }
            _ = Task.Run(() =>
            {
                var queued = _proxyEngine.ScanAndEnqueueWatchFolder(folder);
                Dispatcher.UIThread.Post(() =>
                {
                    ShowGlobalStatus(queued.Count > 0
                        ? $"Queued {queued.Count} clip(s) from '{folder.Name}' for proxy transcoding."
                        : $"All clips in '{folder.Name}' already have up-to-date proxies.");
                });
            });
        }

        [RelayCommand]
        private void DeleteProxyWatchFolder(ProxyWatchFolder? folder)
        {
            if (folder == null) return;
            lock (_allProxyWatchFolders) { _allProxyWatchFolders.Remove(folder); }
            _stateManager.SaveProxyWatchFolders(_allProxyWatchFolders);
            RefreshVisibleProxyWatchFolders();
            ShowGlobalStatus($"Removed Proxy Watch Folder '{folder.Name}' (existing proxy files were not deleted).");
        }

        [RelayCommand]
        private void RequestDeleteProxiesForFolder(ProxyWatchFolder? folder)
        {
            if (folder == null) return;
            var existing = _proxyEngine.FindExistingProxiesForWatchFolder(folder);
            if (existing.Count == 0)
            {
                ShowGlobalStatus($"No generated proxies found to delete for '{folder.Name}'.");
                return;
            }
            _pendingDeleteProxiesFolder = folder;
            DeleteProxiesConfirmText = $"Delete {existing.Count} generated proxy file(s) for '{folder.Name}'? Camera originals will NOT be touched.";
            HasDeleteProxiesConfirm = true;
        }

        [RelayCommand]
        private void CancelDeleteProxies()
        {
            _pendingDeleteProxiesFolder = null;
            HasDeleteProxiesConfirm = false;
        }

        [RelayCommand]
        private void ConfirmDeleteProxies()
        {
            var folder = _pendingDeleteProxiesFolder;
            _pendingDeleteProxiesFolder = null;
            HasDeleteProxiesConfirm = false;
            if (folder == null) return;

            int removed = _proxyEngine.DeleteProxies(folder);
            ShowGlobalStatus($"Deleted {removed} proxy file(s) from '{folder.Name}'. Camera originals untouched.");
        }

        public async Task ExtractProxiesToFolderAsync(ProxyWatchFolder folder, string destinationDir)
        {
            ShowGlobalStatus($"Extracting proxies from '{folder.Name}' to '{destinationDir}'...");
            try
            {
                var (copied, bytes) = await _proxyEngine.ExtractProxiesAsync(folder, destinationDir);
                ShowGlobalStatus(copied > 0
                    ? $"Extracted {copied} proxy file(s) ({bytes / (1024.0 * 1024.0):F1} MB) into '{destinationDir}'."
                    : $"No generated proxies found to extract for '{folder.Name}'.");
            }
            catch (Exception ex)
            {
                ShowGlobalStatus($"Extract Proxies failed: {ex.Message}");
            }
        }

        public void EnqueueQuickProxyPaths(IEnumerable<string> paths)
        {
            var outputMode = IsQuickProxyDedicatedOutput
                ? ProxyOutputLocationMode.DedicatedProxyRootMirrored
                : ProxyOutputLocationMode.BesideOriginalsProxySubfolder;

            if (outputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored &&
                string.IsNullOrWhiteSpace(QuickProxyCustomOutputRoot))
            {
                ShowGlobalStatus("Select a Dedicated Proxy Location folder first (or switch to Beside Originals).");
                return;
            }

            var template = new ProxyWatchFolder
            {
                Id = "quick",
                Name = "Quick Drop",
                OutputMode = outputMode,
                CustomOutputRoot = QuickProxyCustomOutputRoot.Trim(),
                IncludeProxySubfolderInMirror = QuickProxyIncludeProxySubfolder,
                CodecPreset = OptionToCodec(QuickProxyCodecOption),
                ResolutionMode = ProxyResolutionMode.HD1080p,
                BitrateMbps = 8,
                UseHardwareAcceleration = true
            };

            var pathList = paths.ToList();
            _ = Task.Run(() =>
            {
                var queued = _proxyEngine.EnqueuePaths(pathList, template);
                Dispatcher.UIThread.Post(() =>
                {
                    ShowGlobalStatus(queued.Count > 0
                        ? $"Queued {queued.Count} clip(s) for proxy transcoding."
                        : "No new video clips to transcode (all selected clips already have up-to-date proxies or are unsupported).");
                });
            });
        }

        [RelayCommand]
        private void ToggleProxyPause()
        {
            IsProxyPaused = !IsProxyPaused;
            _proxyEngine.SetPaused(IsProxyPaused);
            ProxyPauseButtonText = IsProxyPaused ? "Resume Queue" : "Pause Queue";
            UpdateProxyQueueSummary();
        }

        [RelayCommand]
        private void CancelCurrentProxyJob()
        {
            _proxyEngine.CancelCurrentJob();
            ShowGlobalStatus("Cancelling active proxy transcode...");
        }

        [RelayCommand]
        private void ClearFinishedProxyJobs()
        {
            for (int i = ProxyJobQueue.Count - 1; i >= 0; i--)
            {
                if (!ProxyJobQueue[i].IsActive)
                    ProxyJobQueue.RemoveAt(i);
            }
            OnPropertyChanged(nameof(HasNoProxyJobs));
            UpdateProxyQueueSummary();
        }

        private static ProxyCodecPreset OptionToCodec(string? option) => option switch
        {
            string s when s.StartsWith("H.265", StringComparison.OrdinalIgnoreCase) => ProxyCodecPreset.H265Compact,
            string s when s.Contains("ProRes", StringComparison.OrdinalIgnoreCase) => ProxyCodecPreset.ProRes422Proxy,
            string s when s.Contains("DNxHR", StringComparison.OrdinalIgnoreCase) => ProxyCodecPreset.DnxhrLb,
            _ => ProxyCodecPreset.H264Editorial
        };

        private static string CodecToOption(ProxyCodecPreset preset) => preset switch
        {
            ProxyCodecPreset.H265Compact => "H.265 Compact HEVC (.mp4)",
            ProxyCodecPreset.ProRes422Proxy => "Apple ProRes 422 Proxy (.mov)",
            ProxyCodecPreset.DnxhrLb => "Avid DNxHR LB (.mov)",
            _ => "H.264 1080p Editorial (.mp4)"
        };

        private static ProxyResolutionMode OptionToResolution(string? option) => option switch
        {
            string s when s.StartsWith("720p", StringComparison.OrdinalIgnoreCase) => ProxyResolutionMode.HD720p,
            string s when s.StartsWith("Half", StringComparison.OrdinalIgnoreCase) => ProxyResolutionMode.HalfSource,
            string s when s.StartsWith("Quarter", StringComparison.OrdinalIgnoreCase) => ProxyResolutionMode.QuarterSource,
            _ => ProxyResolutionMode.HD1080p
        };

        private static string ResolutionToOption(ProxyResolutionMode mode) => mode switch
        {
            ProxyResolutionMode.HD720p => "720p (1280x720)",
            ProxyResolutionMode.HalfSource => "Half Source Resolution",
            ProxyResolutionMode.QuarterSource => "Quarter Source Resolution",
            _ => "1080p (1920x1080)"
        };

        private void DisposeProxyGenerator()
        {
            try
            {
                _proxyWatchTimer?.Stop();
                _proxyWatchTimer?.Dispose();
            }
            catch { }
            _proxyEngine.Dispose();
        }
    }
}
