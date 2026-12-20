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
        public ObservableCollection<string> OffloadAutoProxyAdditionalLocations { get; } = new();
        public ObservableCollection<OffloadProxyTargetOption> OffloadAutoProxyCloudTargetChoices { get; } = new();
        public bool HasAvailableProjectCloudTargets => OffloadAutoProxyCloudTargetChoices.Count > 0;
        public bool HasNoAvailableProjectCloudTargets => OffloadAutoProxyCloudTargetChoices.Count == 0;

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
            var sourceRoots = EditProjectOffloadDestinations.Count > 0
                ? EditProjectOffloadDestinations
                : OffloadDestinationRoots;
            OffloadProxyTargetChoices.Clear();
            foreach (var root in sourceRoots)
            {
                bool isChecked = !prevStates.TryGetValue(root, out bool saved) || saved;
                OffloadProxyTargetChoices.Add(new OffloadProxyTargetOption { RootPath = root, IsSelected = isChecked });
            }
        }

        public void AddOffloadAutoProxyLocation(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full;
            try { full = Path.GetFullPath(path.Trim()); } catch { full = path.Trim(); }
            if (!OffloadAutoProxyAdditionalLocations.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
                OffloadAutoProxyAdditionalLocations.Add(full);
        }

        [RelayCommand]
        private async Task RemoveOffloadAutoProxyLocationAsync(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                "Remove custom proxy location?",
                $"Remove '{path}' from this project's auto-proxy locations?\n\nExisting proxy files on disk will not be deleted.",
                "Remove");
            if (!ok) return;

            var match = OffloadAutoProxyAdditionalLocations.FirstOrDefault(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            if (match != null) OffloadAutoProxyAdditionalLocations.Remove(match);
        }

        private void SyncOffloadAutoProxyCloudTargetChoices(IEnumerable<string>? preselectedIds = null)
        {
            var prevStates = OffloadAutoProxyCloudTargetChoices.ToDictionary(x => x.RootPath, x => x.IsSelected, StringComparer.OrdinalIgnoreCase);
            var preSet = preselectedIds != null
                ? new HashSet<string>(preselectedIds.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase)
                : null;

            OffloadAutoProxyCloudTargetChoices.Clear();
            foreach (var t in CloudTargets.Where(t => t.IsEnabled))
            {
                bool isChecked = preSet != null
                    ? (preSet.Count == 0 || preSet.Contains(t.TargetId))
                    : (!prevStates.TryGetValue(t.TargetId, out bool saved) || saved);

                OffloadAutoProxyCloudTargetChoices.Add(new OffloadProxyTargetOption
                {
                    RootPath = t.TargetId,
                    DisplayLabel = $"{t.DisplayNameWithScope}  —  {t.EndpointSummary}",
                    IsSelected = isChecked
                });
            }

            if (OffloadAutoProxyCloudTargetChoices.Count == 0)
                OffloadAutoProxyQueueToCloud = false;

            OnPropertyChanged(nameof(HasAvailableProjectCloudTargets));
            OnPropertyChanged(nameof(HasNoAvailableProjectCloudTargets));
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
            req.AutoProxyAdditionalLocations = OffloadAutoProxyAdditionalLocations
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            req.AutoProxyIncludeProxySubfolder = OffloadAutoProxyIncludeSubfolder;
            req.AutoProxyCodecPreset = OptionToCodec(SelectedOffloadProxyCodecOption);
            req.AutoProxyResolutionMode = OptionToResolution(SelectedOffloadProxyResolutionOption);
            req.AutoProxyBitrateMbps = Math.Clamp(OffloadAutoProxyBitrateMbps, 1, 100);
            req.AutoProxyUseGpu = OffloadAutoProxyUseGpu;
            req.AutoProxyLutPath = OffloadAutoProxyLutPath.Trim();
            req.AutoProxyBurnInTimecode = OffloadAutoProxyBurnInTimecode;
            req.AutoProxyBurnInClipName = OffloadAutoProxyBurnInClipName;
            var selectedCloudIds = OffloadAutoProxyCloudTargetChoices
                .Where(c => c.IsSelected)
                .Select(c => c.RootPath)
                .ToList();
            req.AutoProxyQueueToCloud = OffloadAutoProxyQueueToCloud && selectedCloudIds.Count > 0;
            req.AutoProxyCloudTargetIds = selectedCloudIds;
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
                AutoCloudTargetIds = req.AutoProxyCloudTargetIds.ToList(),
                OutputMode = req.AutoProxyTargetMode == OffloadProxyTargetMode.CustomLocation
                    ? ProxyOutputLocationMode.DedicatedProxyRootMirrored
                    : ProxyOutputLocationMode.BesideOriginalsProxySubfolder,
                CustomOutputRoot = req.AutoProxyCustomLocationRoot,
                IncludeProxySubfolderInMirror = req.AutoProxyIncludeProxySubfolder
            };

            string ext = ProxyWatchFolder.GetOutputExtension(req.AutoProxyCodecPreset);
            var backupTargetRoots = req.AutoProxyTargetMode switch
            {
                OffloadProxyTargetMode.SelectedBackups => req.DestinationRoots
                    .Where(r => req.AutoProxySelectedDestinationRoots.Any(s => string.Equals(s, r, StringComparison.OrdinalIgnoreCase)))
                    .ToList(),
                OffloadProxyTargetMode.AllBackups => req.DestinationRoots.ToList(),
                _ => new List<string>()
            };

            // Combine all additional/custom proxy locations (supports multiple locations alongside All/Selected Backups OR standalone!)
            var additionalProxyRoots = new List<string>();
            if (req.AutoProxyAdditionalLocations != null)
            {
                foreach (var loc in req.AutoProxyAdditionalLocations)
                    if (!string.IsNullOrWhiteSpace(loc)) additionalProxyRoots.Add(Path.GetFullPath(loc));
            }
            if (!string.IsNullOrWhiteSpace(req.AutoProxyCustomLocationRoot))
            {
                string legacyFull = Path.GetFullPath(req.AutoProxyCustomLocationRoot);
                if (!additionalProxyRoots.Any(p => string.Equals(p, legacyFull, StringComparison.OrdinalIgnoreCase)))
                    additionalProxyRoots.Add(legacyFull);
            }

            int queuedCount = 0;
            foreach (var clipPath in Directory.EnumerateFiles(primaryOffloadFolder, "*", SearchOption.AllDirectories))
            {
                if (!ProxyTranscodeEngine.IsSupportedVideoFile(clipPath)) continue;
                string? parentName = Path.GetFileName(Path.GetDirectoryName(clipPath));
                if (string.Equals(parentName, "Proxy", StringComparison.OrdinalIgnoreCase)) continue;

                string relToRoll = Path.GetRelativePath(primaryOffloadFolder, clipPath);
                string relDir = Path.GetDirectoryName(relToRoll) ?? string.Empty;
                string proxyFileName = Path.GetFileNameWithoutExtension(clipPath) + ext;

                // Exact 1:1 project-relative cloud path (matches local drive folder tree)
                string cloudRelDir = string.IsNullOrEmpty(relDir)
                    ? resolvedSubPath.Replace('\\', '/').Trim('/')
                    : $"{resolvedSubPath.Replace('\\', '/').Trim('/')}/{relDir.Replace('\\', '/').Trim('/')}";
                bool useProxySubInCloud = backupTargetRoots.Count > 0 || req.AutoProxyIncludeProxySubfolder;
                string cloudRelPath = !useProxySubInCloud
                    ? (string.IsNullOrEmpty(cloudRelDir) ? proxyFileName : $"{cloudRelDir}/{proxyFileName}")
                    : (string.IsNullOrEmpty(cloudRelDir) ? $"Proxy/{proxyFileName}" : $"{cloudRelDir}/Proxy/{proxyFileName}");

                var allOutputs = new List<string>();

                // 1. Backup drives (<Target>\<ResolvedProjectPath>\...\Proxy\<clip>)
                foreach (var root in backupTargetRoots)
                {
                    string rollDir = Path.Combine(root, resolvedSubPath);
                    string clipDir = string.IsNullOrEmpty(relDir) ? rollDir : Path.Combine(rollDir, relDir);
                    allOutputs.Add(Path.Combine(clipDir, "Proxy", proxyFileName));
                }

                // 2. Additional / Custom proxy locations (mirrors project folder structure without originals!)
                foreach (var customRoot in additionalProxyRoots)
                {
                    string customBase = Path.Combine(customRoot, resolvedSubPath);
                    string outDir = string.IsNullOrEmpty(relDir) ? customBase : Path.Combine(customBase, relDir);
                    if (req.AutoProxyIncludeProxySubfolder) outDir = Path.Combine(outDir, "Proxy");
                    allOutputs.Add(Path.Combine(outDir, proxyFileName));
                }

                var distinctOutputs = allOutputs
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (distinctOutputs.Count == 0) continue;

                string primaryOut = distinctOutputs[0];
                var mirrors = distinctOutputs.Skip(1).ToList();
                if (_proxyEngine.TryEnqueueClip(clipPath, settingsTemplate, primaryOffloadFolder, explicitOutputPath: primaryOut, additionalMirrorOutputs: mirrors, projectRelativeCloudPath: cloudRelPath) != null)
                    queuedCount++;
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
                    if (!ProxyJobQueue.Contains(job))
                        ProxyJobQueue.Insert(0, job);
                    OnPropertyChanged(nameof(HasNoProxyJobs));
                    UpdateProxyQueueSummary();
                    PersistProxyQueue();
                    UpdateVolumeBusyLocks();
                });
            };

            _proxyEngine.JobStarted += _ =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    UpdateProxyQueueSummary();
                    PersistProxyQueue();
                    UpdateVolumeBusyLocks();
                });
            };

            _proxyEngine.JobCompleted += job =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    UpdateProxyQueueSummary();
                    PersistProxyQueue();
                    UpdateVolumeBusyLocks();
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

            // Restore any persisted Queued proxy jobs across app restarts / updates!
            var savedProxyJobs = _stateManager.LoadProxyQueue();
            var restoredJobs = _proxyEngine.RestorePersistedJobs(savedProxyJobs);
            foreach (var rj in restoredJobs)
            {
                ProxyJobQueue.Add(rj);
            }
            OnPropertyChanged(nameof(HasNoProxyJobs));
            UpdateProxyQueueSummary();
            PersistProxyQueue();
            OffloadDestinationRoots.CollectionChanged += (_, _) => SyncOffloadProxyTargetChoices();
            SyncOffloadProxyTargetChoices();
            EditorPeerPaths.CollectionChanged += (_, _) => SyncProfileProxyTargetChoices();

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

            var allowedIds = job.SettingsSnapshot.AutoCloudTargetIds;
            var enabledTargets = CloudTargets
                .Where(t => t.IsEnabled && t.IncludeProxies &&
                            (allowedIds == null || allowedIds.Count == 0 ||
                             allowedIds.Any(id => string.Equals(id, t.TargetId, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            if (enabledTargets.Count == 0) return;

            var fi = new FileInfo(job.OutputPath);
            string relativeKey = ResolveOneToOneCloudRelativePath(job, fi.Name);

            foreach (var target in enabledTargets)
            {
                var item = new CloudUploadItem
                {
                    TargetId = target.TargetId,
                    TargetName = target.Name,
                    ProjectId = HasRealActiveProject ? (ActiveProject?.ProjectId ?? string.Empty) : string.Empty,
                    SourceFilePath = job.OutputPath,
                    RelativeTargetKey = relativeKey,
                    FileName = fi.Name,
                    SizeBytes = fi.Length,
                    Status = CloudUploadStatus.Queued
                };
                lock (_cloudQueueLock) { CloudUploadQueue.Insert(0, item); }
            }

            PersistCloudQueue();
            UpdateCloudQueueStats();
            ShowGlobalStatus($"Auto-queued proxy '{fi.Name}' to {enabledTargets.Count} Cloud Delivery target(s) ({relativeKey}).");
        }

        private string ResolveOneToOneCloudRelativePath(ProxyJobItem job, string fallbackFileName)
        {
            string? relPath = null;

            // 1. Explicit 1:1 project-relative cloud path (set by Offload Auto-Proxy / Sync Auto-Proxy)
            if (!string.IsNullOrWhiteSpace(job.ProjectRelativeCloudPath))
            {
                relPath = job.ProjectRelativeCloudPath.Replace('\\', '/').Trim('/');
            }

            // 2. Match against Active Project's Backup Drives or Custom Proxy Root (1:1 local-to-online mirror)
            if (string.IsNullOrEmpty(relPath) && HasRealActiveProject && ActiveProject != null)
            {
                relPath = ActiveProject.TryGetProjectRelativePath(job.OutputPath, OffloadDestinationRoots);
            }

            // 3. Preserve relative tree from Watch Folder's CustomOutputRoot or SourceFolder
            if (string.IsNullOrEmpty(relPath))
            {
                string? anchorRoot = job.SettingsSnapshot.OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored &&
                                     !string.IsNullOrWhiteSpace(job.SettingsSnapshot.CustomOutputRoot)
                    ? job.SettingsSnapshot.CustomOutputRoot
                    : job.SettingsSnapshot.SourceFolderPath;

                if (!string.IsNullOrWhiteSpace(anchorRoot))
                {
                    try
                    {
                        string fullAnchor = Path.GetFullPath(anchorRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                        string fullOut = Path.GetFullPath(job.OutputPath);
                        if (fullOut.StartsWith(fullAnchor, StringComparison.OrdinalIgnoreCase))
                        {
                            string candidate = Path.GetRelativePath(anchorRoot, fullOut).Replace('\\', '/').Trim('/');
                            if (!string.IsNullOrWhiteSpace(candidate) && !candidate.StartsWith("..", StringComparison.Ordinal))
                                relPath = candidate;
                        }
                    }
                    catch { }
                }
            }

            // 4. Final fallback for standalone single-file drops
            if (string.IsNullOrEmpty(relPath))
            {
                relPath = $"Proxy/{fallbackFileName}";
            }

            // Optional custom subfolder prefix (preserves the full 1:1 tree underneath it)
            string customSub = NormalizeCloudSubFolder(job.SettingsSnapshot.AutoCloudCustomSubFolder);
            return string.IsNullOrEmpty(customSub) ? relPath : $"{customSub}/{relPath}";
        }

        private static string NormalizeCloudSubFolder(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = FilmrauschDITSuite.IO.Cloud.RcloneService.ParseCloudFolderLink(trimmed);
                if (!string.IsNullOrWhiteSpace(parsed.RemoteSubPath))
                    return parsed.RemoteSubPath.Replace('\\', '/').Trim('/');
            }
            return trimmed.Replace('\\', '/').Trim('/');
        }

        private void UpdateProxyQueueSummary()
        {
            var activeJob = ProxyJobQueue.FirstOrDefault(j => j.Status == ProxyJobStatus.Transcoding);
            int encoding = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Transcoding);
            int queued = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Queued);
            int done = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Completed);
            int failed = ProxyJobQueue.Count(j => j.Status == ProxyJobStatus.Failed);
            string prefix = IsProxyPaused ? "PAUSED • " : string.Empty;

            // Compute total Queue ETA (active clip ETA + queued clips scaled by source file size ratio)
            string etaSegment = string.Empty;
            if (!IsProxyPaused && activeJob?.EstimatedRemaining is { } activeEta)
            {
                double totalSeconds = activeEta.TotalSeconds;
                if (queued > 0 && activeJob.ProgressPercent > 1.0)
                {
                    try
                    {
                        long activeSize = File.Exists(activeJob.SourcePath) ? new FileInfo(activeJob.SourcePath).Length : 0;
                        double activeTotalEstSec = activeEta.TotalSeconds / Math.Max(0.02, (100.0 - activeJob.ProgressPercent) / 100.0);
                        if (activeSize > 0 && activeTotalEstSec > 0.1)
                        {
                            double secPerByte = activeTotalEstSec / activeSize;
                            foreach (var q in ProxyJobQueue.Where(j => j.Status == ProxyJobStatus.Queued))
                            {
                                long qSize = File.Exists(q.SourcePath) ? new FileInfo(q.SourcePath).Length : activeSize;
                                totalSeconds += qSize * secPerByte;
                            }
                        }
                    }
                    catch { }
                }
                etaSegment = $" • Queue {FilmrauschDITSuite.Core.Engine.EtaEstimator.FormatEta(TimeSpan.FromSeconds(totalSeconds))}";
            }

            ProxyQueueSummary = $"{prefix}{encoding} encoding • {queued} queued • {done} completed" +
                                (failed > 0 ? $" • {failed} failed" : string.Empty) +
                                etaSegment;
            NotifyWorkLockStateChanged();
        }

        private void PersistProxyQueue(bool synchronous = false)
        {
            var pending = ProxyJobQueue
                .Where(j => j.Status is ProxyJobStatus.Queued or ProxyJobStatus.Transcoding)
                .ToList();

            if (synchronous)
            {
                try { _stateManager.SaveProxyQueue(pending); } catch { }
            }
            else
            {
                _ = Task.Run(() => { try { _stateManager.SaveProxyQueue(pending); } catch { } });
            }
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

            if (outputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored)
            {
                if (string.IsNullOrWhiteSpace(EditProxyCustomOutputRoot))
                {
                    ProxyValidationError = "Please choose a Dedicated Proxy Location folder so proxies never live beside originals.";
                    HasProxyValidationError = true;
                    return;
                }

                if (ProxyTranscodeEngine.ArePathsOverlapping(EditProxySourceFolder, EditProxyCustomOutputRoot))
                {
                    ProxyValidationError = "Dedicated Proxy Location cannot be the same as or inside the Source Media Folder (use 'Beside Originals' mode instead).";
                    HasProxyValidationError = true;
                    return;
                }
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
                int alreadyInQueue = _proxyEngine.GetActiveOrQueuedCountForFolder(folder);
                Dispatcher.UIThread.Post(() =>
                {
                    if (queued.Count > 0)
                    {
                        string pausedNote = IsProxyPaused ? " (queue paused — click 'Resume Queue' to start)" : string.Empty;
                        ShowGlobalStatus($"Queued {queued.Count} clip(s) from '{folder.Name}' for proxy transcoding{pausedNote}.");
                    }
                    else if (alreadyInQueue > 0)
                    {
                        ShowGlobalStatus($"{alreadyInQueue} clip(s) from '{folder.Name}' are already in the transcode queue" +
                                         (IsProxyPaused ? " (paused — click 'Resume Queue' to render)." : "."));
                    }
                    else
                    {
                        ShowGlobalStatus($"All clips in '{folder.Name}' already have up-to-date proxies.");
                    }
                });
            });
        }

        [RelayCommand]
        private async Task DeleteProxyWatchFolderAsync(ProxyWatchFolder? folder)
        {
            if (folder == null) return;
            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Remove proxy watch folder \"{folder.Name}\"?",
                $"Stop watching '{folder.SourceFolderPath}' and remove this watch folder?\n\nExisting clips and proxies on disk will not be deleted.",
                "Remove");
            if (!ok) return;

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
            UpdateVolumeBusyLocks();
        }

        [RelayCommand]
        private void CancelCurrentProxyJob()
        {
            _proxyEngine.CancelCurrentJob();
            ShowGlobalStatus("Cancelling active proxy transcode...");
        }

        [RelayCommand]
        private void CancelAllProxyJobs()
        {
            int count = _proxyEngine.CancelAllJobs();
            // Also mark any UI-only queued items cancelled
            foreach (var job in ProxyJobQueue.Where(j => j.Status == ProxyJobStatus.Queued).ToList())
            {
                job.Status = ProxyJobStatus.Cancelled;
                job.StatusDetail = "Cancelled (queue cleared)";
                count++;
            }
            UpdateProxyQueueSummary();
            PersistProxyQueue();
            UpdateVolumeBusyLocks();
            ShowGlobalStatus(count > 0
                ? $"Cancelled entire Proxy Generator queue ({count} job(s) aborted & temp files cleaned)."
                : "Proxy Generator queue is already idle.");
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
            PersistProxyQueue();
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

        // --- SYNC PROFILE EDITOR: AUTO-PROXY & CLOUD DELIVERY ---
        [ObservableProperty] private bool _editSyncAutoGenerateProxies = false;
        [ObservableProperty] private string _selectedSyncProxyTargetModeOption = "All Online Peer Folders (<Peer>\\...\\Proxy\\)";
        public string[] SyncProxyTargetModeOptions { get; } =
        {
            "All Online Peer Folders (<Peer>\\...\\Proxy\\)",
            "Selected Peer Folders Only",
            "Custom Proxy Location (Mirrored — Originals Untouched)"
        };
        [ObservableProperty] private bool _isSyncProxySelectedPeersMode = false;
        [ObservableProperty] private bool _isSyncProxyCustomLocationMode = false;
        public ObservableCollection<OffloadProxyTargetOption> SyncProxyTargetChoices { get; } = new();

        [ObservableProperty] private string _editSyncAutoProxyCustomLocationRoot = string.Empty;
        [ObservableProperty] private bool _editSyncAutoProxyIncludeSubfolder = true;
        [ObservableProperty] private string _selectedSyncProxyCodecOption = "H.264 1080p Editorial (.mp4)";
        [ObservableProperty] private string _selectedSyncProxyResolutionOption = "1080p (1920x1080)";
        [ObservableProperty] private int _editSyncAutoProxyBitrateMbps = 8;
        [ObservableProperty] private bool _editSyncAutoProxyUseGpu = true;
        [ObservableProperty] private string _editSyncAutoProxyLutPath = string.Empty;
        [ObservableProperty] private bool _editSyncAutoProxyBurnInTimecode = false;
        [ObservableProperty] private bool _editSyncAutoProxyBurnInClipName = false;
        [ObservableProperty] private bool _editSyncAutoProxyQueueToCloud = false;
        [ObservableProperty] private bool _editSyncAutoCloudUploadSyncedFiles = false;
        [ObservableProperty] private string _editSyncAutoCloudCustomSubFolder = string.Empty;
        public ObservableCollection<OffloadProxyTargetOption> SyncCloudTargetChoices { get; } = new();
        public bool ShowSyncCloudRoutingBox => EditSyncAutoProxyQueueToCloud || EditSyncAutoCloudUploadSyncedFiles;
        public bool HasSyncCloudTargets => SyncCloudTargetChoices.Count > 0;

        partial void OnEditSyncAutoProxyQueueToCloudChanged(bool value) => OnPropertyChanged(nameof(ShowSyncCloudRoutingBox));
        partial void OnEditSyncAutoCloudUploadSyncedFilesChanged(bool value) => OnPropertyChanged(nameof(ShowSyncCloudRoutingBox));

        private void SyncProfileCloudTargetChoices(IEnumerable<string>? preselectedIds = null)
        {
            HashSet<string>? selectedSet = preselectedIds != null
                ? new HashSet<string>(preselectedIds, StringComparer.OrdinalIgnoreCase)
                : null;
            SyncCloudTargetChoices.Clear();
            foreach (var ct in CloudTargets)
            {
                bool isChecked = selectedSet == null || selectedSet.Count == 0 || selectedSet.Contains(ct.TargetId);
                SyncCloudTargetChoices.Add(new OffloadProxyTargetOption
                {
                    RootPath = ct.TargetId,
                    DisplayLabel = $"{ct.DisplayNameWithScope}  ({ct.ProviderBadge})",
                    IsSelected = isChecked
                });
            }
            OnPropertyChanged(nameof(HasSyncCloudTargets));
        }

        // --- EXPANDABLE HARDWARE BAY SUBFOLDER BROWSER COMMANDS ---
        [RelayCommand]
        private async Task ToggleVolumeFolderTreeAsync(VolumeEntity? volume)
        {
            if (volume == null) return;
            if (volume.IsFolderTreeExpanded)
            {
                volume.IsFolderTreeExpanded = false;
                return;
            }

            string root = volume.LastKnownLetter.TrimEnd('\\') + "\\";
            if (!Directory.Exists(root))
            {
                ShowGlobalStatus($"Drive {volume.LastKnownLetter} is not readable (offline or fake-formatted).");
                return;
            }

            volume.IsFolderTreeExpanded = true;
            var children = await Task.Run(() => VolumeFolderNode.EnumerateChildFolders(root));
            volume.RootFolders.Clear();
            foreach (var c in children) volume.RootFolders.Add(c);
        }

        [RelayCommand]
        private async Task ToggleFolderNodeExpandAsync(VolumeFolderNode? node)
        {
            if (node == null) return;
            if (node.IsExpanded)
            {
                node.IsExpanded = false;
                return;
            }

            if (!node.HasLoadedChildren)
            {
                var children = await Task.Run(() => VolumeFolderNode.EnumerateChildFolders(node.FullPath));
                node.Children.Clear();
                foreach (var c in children) node.Children.Add(c);
                node.HasLoadedChildren = true;
            }
            node.IsExpanded = true;
        }

        partial void OnSelectedSyncProxyTargetModeOptionChanged(string value)
        {
            IsSyncProxySelectedPeersMode = value != null && value.StartsWith("Selected", StringComparison.OrdinalIgnoreCase);
            IsSyncProxyCustomLocationMode = value != null && value.StartsWith("Custom", StringComparison.OrdinalIgnoreCase);
            if (IsSyncProxySelectedPeersMode) SyncProfileProxyTargetChoices();
        }

        private void SyncProfileProxyTargetChoices(IEnumerable<string>? preselected = null)
        {
            HashSet<string>? preselectedSet = preselected != null
                ? new HashSet<string>(preselected, StringComparer.OrdinalIgnoreCase)
                : null;
            var prevStates = SyncProxyTargetChoices.ToDictionary(x => x.RootPath, x => x.IsSelected, StringComparer.OrdinalIgnoreCase);

            SyncProxyTargetChoices.Clear();
            foreach (var peer in EditorPeerPaths)
            {
                bool isChecked = preselectedSet != null
                    ? (preselectedSet.Count == 0 || preselectedSet.Contains(peer))
                    : (!prevStates.TryGetValue(peer, out bool saved) || saved);
                SyncProxyTargetChoices.Add(new OffloadProxyTargetOption { RootPath = peer, IsSelected = isChecked });
            }
        }

        private void ResetSyncAutoProxyEditor()
        {
            EditSyncAutoGenerateProxies = false;
            SelectedSyncProxyTargetModeOption = SyncProxyTargetModeOptions[0];
            EditSyncAutoProxyCustomLocationRoot = string.Empty;
            EditSyncAutoProxyIncludeSubfolder = true;
            SelectedSyncProxyCodecOption = ProxyCodecOptions[0];
            SelectedSyncProxyResolutionOption = ProxyResolutionOptions[0];
            EditSyncAutoProxyBitrateMbps = 8;
            EditSyncAutoProxyUseGpu = true;
            EditSyncAutoProxyLutPath = string.Empty;
            EditSyncAutoProxyBurnInTimecode = false;
            EditSyncAutoProxyBurnInClipName = false;
            EditSyncAutoProxyQueueToCloud = false;
            EditSyncAutoCloudUploadSyncedFiles = false;
            EditSyncAutoCloudCustomSubFolder = string.Empty;
            SyncProfileProxyTargetChoices();
            SyncProfileCloudTargetChoices();
        }

        private void LoadSyncAutoProxyEditor(SyncProfile profile)
        {
            EditSyncAutoGenerateProxies = profile.AutoGenerateProxies;
            SelectedSyncProxyTargetModeOption = profile.AutoProxyTargetMode switch
            {
                OffloadProxyTargetMode.SelectedBackups => SyncProxyTargetModeOptions[1],
                OffloadProxyTargetMode.CustomLocation => SyncProxyTargetModeOptions[2],
                _ => SyncProxyTargetModeOptions[0]
            };
            EditSyncAutoProxyCustomLocationRoot = profile.AutoProxyCustomLocationRoot ?? string.Empty;
            EditSyncAutoProxyIncludeSubfolder = profile.AutoProxyIncludeProxySubfolder;
            SelectedSyncProxyCodecOption = CodecToOption(profile.AutoProxyCodecPreset);
            SelectedSyncProxyResolutionOption = ResolutionToOption(profile.AutoProxyResolutionMode);
            EditSyncAutoProxyBitrateMbps = Math.Clamp(profile.AutoProxyBitrateMbps, 1, 100);
            EditSyncAutoProxyUseGpu = profile.AutoProxyUseGpu;
            EditSyncAutoProxyLutPath = profile.AutoProxyLutPath ?? string.Empty;
            EditSyncAutoProxyBurnInTimecode = profile.AutoProxyBurnInTimecode;
            EditSyncAutoProxyBurnInClipName = profile.AutoProxyBurnInClipName;
            EditSyncAutoProxyQueueToCloud = profile.AutoProxyQueueToCloud;
            EditSyncAutoCloudUploadSyncedFiles = profile.AutoCloudUploadSyncedFiles;
            EditSyncAutoCloudCustomSubFolder = profile.AutoCloudCustomSubFolder ?? string.Empty;
            SyncProfileProxyTargetChoices(profile.AutoProxySelectedPeerFolders);
            SyncProfileCloudTargetChoices(profile.AutoCloudTargetIds);
        }

        private void ApplySyncAutoProxyEditor(SyncProfile profile)
        {
            profile.AutoGenerateProxies = EditSyncAutoGenerateProxies;
            profile.AutoProxyTargetMode = IsSyncProxyCustomLocationMode
                ? OffloadProxyTargetMode.CustomLocation
                : (IsSyncProxySelectedPeersMode ? OffloadProxyTargetMode.SelectedBackups : OffloadProxyTargetMode.AllBackups);
            profile.AutoProxySelectedPeerFolders = SyncProxyTargetChoices
                .Where(c => c.IsSelected)
                .Select(c => c.RootPath)
                .ToList();
            profile.AutoProxyCustomLocationRoot = EditSyncAutoProxyCustomLocationRoot?.Trim() ?? string.Empty;
            profile.AutoProxyIncludeProxySubfolder = EditSyncAutoProxyIncludeSubfolder;
            profile.AutoProxyCodecPreset = OptionToCodec(SelectedSyncProxyCodecOption);
            profile.AutoProxyResolutionMode = OptionToResolution(SelectedSyncProxyResolutionOption);
            profile.AutoProxyBitrateMbps = Math.Clamp(EditSyncAutoProxyBitrateMbps, 1, 100);
            profile.AutoProxyUseGpu = EditSyncAutoProxyUseGpu;
            profile.AutoProxyLutPath = EditSyncAutoProxyLutPath?.Trim() ?? string.Empty;
            profile.AutoProxyBurnInTimecode = EditSyncAutoProxyBurnInTimecode;
            profile.AutoProxyBurnInClipName = EditSyncAutoProxyBurnInClipName;
            profile.AutoProxyQueueToCloud = EditSyncAutoProxyQueueToCloud;
            profile.AutoCloudUploadSyncedFiles = EditSyncAutoCloudUploadSyncedFiles;
            profile.AutoCloudCustomSubFolder = EditSyncAutoCloudCustomSubFolder?.Trim() ?? string.Empty;
            var checkedCloudIds = SyncCloudTargetChoices.Where(c => c.IsSelected).Select(c => c.RootPath).ToList();
            profile.AutoCloudTargetIds = checkedCloudIds.Count == SyncCloudTargetChoices.Count ? new List<string>() : checkedCloudIds;
        }

        private void EnqueuePostSyncProxiesAndCloud(SyncProfile profile, TransferRecord auditRecord)
        {
            if (profile == null || auditRecord == null) return;
            if (!profile.AutoGenerateProxies && !profile.AutoCloudUploadSyncedFiles) return;

            var changedFiles = auditRecord.Files
                .Where(f => f.ActionKind == "Copied" || f.ActionKind == "Updated")
                .ToList();
            if (changedFiles.Count == 0) return;

            // 1. Seamless Auto-Cloud Delivery of synced proxies/LUTs/reports (filtered by this Sync Profile's selected Cloud Targets & Subfolder!)
            if (profile.AutoCloudUploadSyncedFiles)
            {
                var allowedIds = profile.AutoCloudTargetIds;
                var enabledTargets = _allCloudTargets
                    .Where(t => t.IsEnabled &&
                                (t.IsGlobal || (!string.IsNullOrEmpty(profile.ProjectId) &&
                                                string.Equals(t.ProjectId, profile.ProjectId, StringComparison.OrdinalIgnoreCase))) &&
                                (allowedIds == null || allowedIds.Count == 0 ||
                                 allowedIds.Any(id => string.Equals(id, t.TargetId, StringComparison.OrdinalIgnoreCase))))
                    .ToList();
                string customSub = NormalizeCloudSubFolder(profile.AutoCloudCustomSubFolder);
                if (enabledTargets.Count > 0)
                {
                    int cloudQueued = 0;
                    var pendingCloudItems = new List<CloudUploadItem>();
                    var settings = _stateManager.LoadSettings();
                    double maxProxyMbps = double.TryParse(settings.BitrateThreshold, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedMbps) && parsedMbps > 0 ? parsedMbps : 12.0;
                    foreach (var f in changedFiles)
                    {
                        string? localPath = f.DestinationPaths.FirstOrDefault(File.Exists)
                            ?? (File.Exists(f.SourcePath) ? f.SourcePath : null);
                        if (string.IsNullOrEmpty(localPath)) continue;

                        foreach (var target in enabledTargets)
                        {
                            if (!_cloudEngine.IsFileEligibleForTarget(localPath, f.RelativePath, target, maxProxyMbps))
                                continue;

                            var fi = new FileInfo(localPath);
                            string? projRel = HasRealActiveProject ? ActiveProject?.TryGetProjectRelativePath(localPath, OffloadDestinationRoots) : null;
                            string baseRel = !string.IsNullOrEmpty(projRel)
                                ? projRel
                                : f.RelativePath.Replace('\\', '/').TrimStart('/');
                            string relKey = !string.IsNullOrEmpty(customSub)
                                ? $"{customSub}/{baseRel}"
                                : baseRel;
                            pendingCloudItems.Add(new CloudUploadItem
                            {
                                TargetId = target.TargetId,
                                TargetName = target.Name,
                                ProjectId = profile.ProjectId ?? string.Empty,
                                SourceFilePath = localPath,
                                RelativeTargetKey = relKey,
                                FileName = fi.Name,
                                SizeBytes = fi.Length,
                                Status = CloudUploadStatus.Queued
                            });
                            cloudQueued++;
                        }
                    }

                    if (cloudQueued > 0)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            lock (_cloudQueueLock)
                            {
                                foreach (var item in pendingCloudItems)
                                    CloudUploadQueue.Insert(0, item);
                            }
                            PersistCloudQueue();
                            UpdateCloudQueueStats();
                            ShowGlobalStatus($"Sync Cloud Delivery: queued {cloudQueued} file(s) from '{profile.Name}'.");
                        });
                    }
                }
            }

            // 2. Post-Sync Auto-Proxy Generation (1x transcode -> N peers or Custom Mirrored Location)
            if (!profile.AutoGenerateProxies) return;

            var onlinePeers = profile.PeerFolders.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)).ToList();
            if (onlinePeers.Count == 0) return;

            var targetPeers = profile.AutoProxyTargetMode switch
            {
                OffloadProxyTargetMode.SelectedBackups => onlinePeers
                    .Where(p => profile.AutoProxySelectedPeerFolders.Any(s => string.Equals(s, p, StringComparison.OrdinalIgnoreCase)))
                    .ToList(),
                OffloadProxyTargetMode.AllBackups => onlinePeers,
                _ => new List<string>()
            };

            string ext = ProxyWatchFolder.GetOutputExtension(profile.AutoProxyCodecPreset);
            var settingsTemplate = new ProxyWatchFolder
            {
                Id = $"sync_{profile.SyncID}",
                Name = $"Sync: {profile.Name}",
                ProjectId = profile.ProjectId,
                SourceFolderPath = onlinePeers[0],
                CodecPreset = profile.AutoProxyCodecPreset,
                ResolutionMode = profile.AutoProxyResolutionMode,
                BitrateMbps = profile.AutoProxyBitrateMbps,
                UseHardwareAcceleration = profile.AutoProxyUseGpu,
                LutCubePath = profile.AutoProxyLutPath,
                BurnInTimecode = profile.AutoProxyBurnInTimecode,
                BurnInClipName = profile.AutoProxyBurnInClipName,
                AutoQueueToCloudDelivery = profile.AutoProxyQueueToCloud,
                AutoCloudTargetIds = profile.AutoCloudTargetIds != null ? new List<string>(profile.AutoCloudTargetIds) : new List<string>(),
                AutoCloudCustomSubFolder = profile.AutoCloudCustomSubFolder ?? string.Empty,
                OutputMode = profile.AutoProxyTargetMode == OffloadProxyTargetMode.CustomLocation
                    ? ProxyOutputLocationMode.DedicatedProxyRootMirrored
                    : ProxyOutputLocationMode.BesideOriginalsProxySubfolder,
                CustomOutputRoot = profile.AutoProxyCustomLocationRoot,
                IncludeProxySubfolderInMirror = profile.AutoProxyIncludeProxySubfolder
            };

            int proxyQueued = 0;
            foreach (var f in changedFiles)
            {
                string? clipPath = f.DestinationPaths.FirstOrDefault(File.Exists)
                    ?? (File.Exists(f.SourcePath) ? f.SourcePath : null);
                if (string.IsNullOrEmpty(clipPath) || !ProxyTranscodeEngine.IsSupportedVideoFile(clipPath))
                    continue;

                string? parentName = Path.GetFileName(Path.GetDirectoryName(clipPath));
                if (string.Equals(parentName, "Proxy", StringComparison.OrdinalIgnoreCase)) continue;

                string relDir = Path.GetDirectoryName(f.RelativePath) ?? string.Empty;
                string proxyFileName = Path.GetFileNameWithoutExtension(clipPath) + ext;

                if (profile.AutoProxyTargetMode == OffloadProxyTargetMode.CustomLocation &&
                    !string.IsNullOrWhiteSpace(profile.AutoProxyCustomLocationRoot))
                {
                    string customBase = Path.GetFullPath(profile.AutoProxyCustomLocationRoot);
                    string outDir = string.IsNullOrEmpty(relDir) ? customBase : Path.Combine(customBase, relDir);
                    if (profile.AutoProxyIncludeProxySubfolder) outDir = Path.Combine(outDir, "Proxy");
                    string customOut = Path.Combine(outDir, proxyFileName);

                    string? projRel = HasRealActiveProject ? ActiveProject?.TryGetProjectRelativePath(customOut, OffloadDestinationRoots) : null;
                    string syncCloudRel = !string.IsNullOrEmpty(projRel)
                        ? projRel
                        : Path.GetRelativePath(customBase, customOut).Replace('\\', '/').Trim('/');

                    if (_proxyEngine.TryEnqueueClip(clipPath, settingsTemplate, onlinePeers[0], explicitOutputPath: customOut, projectRelativeCloudPath: syncCloudRel) != null)
                        proxyQueued++;
                }
                else
                {
                    if (targetPeers.Count == 0) continue;
                    var outputs = targetPeers.Select(peer =>
                    {
                        string clipDir = string.IsNullOrEmpty(relDir) ? peer : Path.Combine(peer, relDir);
                        return Path.Combine(clipDir, "Proxy", proxyFileName);
                    }).ToList();

                    string primaryOut = outputs[0];
                    var mirrors = outputs.Skip(1).ToList();
                    string? projRel = HasRealActiveProject ? ActiveProject?.TryGetProjectRelativePath(primaryOut, OffloadDestinationRoots) : null;
                    string syncCloudRel = !string.IsNullOrEmpty(projRel)
                        ? projRel
                        : (string.IsNullOrEmpty(relDir) ? $"Proxy/{proxyFileName}" : $"{relDir.Replace('\\', '/').Trim('/')}/Proxy/{proxyFileName}");

                    if (_proxyEngine.TryEnqueueClip(clipPath, settingsTemplate, onlinePeers[0], explicitOutputPath: primaryOut, additionalMirrorOutputs: mirrors, projectRelativeCloudPath: syncCloudRel) != null)
                        proxyQueued++;
                }
            }

            if (proxyQueued > 0)
            {
                string pausedNote = _proxyEngine.IsPaused ? " (queue paused — click 'Resume Queue' in Proxy Generator)" : string.Empty;
                string cloudNote = profile.AutoProxyQueueToCloud ? " + Auto-Cloud Delivery" : string.Empty;
                Dispatcher.UIThread.Post(() =>
                    ShowGlobalStatus($"Sync Auto-Proxy: queued {proxyQueued} newly synced clip(s) from '{profile.Name}'{cloudNote}{pausedNote}."));
            }
        }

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
