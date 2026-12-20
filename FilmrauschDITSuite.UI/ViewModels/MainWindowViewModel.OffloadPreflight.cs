using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Offload;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- PHASE 2: OFFLOAD READY SUMMARY & MANDATORY PREFLIGHT MODAL (Boards 21, 22, 23) ---

        [ObservableProperty] private bool _isOffloadPreflightModalOpen;
        [ObservableProperty] private OffloadExecutionPlan? _activeOffloadPlan;
        [ObservableProperty] private int _offloadPreflightTabIndex; // 0=Renames, 1=Skipped, 2=Ignored, 3=Folders
        [ObservableProperty] private bool _offloadPreflightConfirmOnlineOnly;
        [ObservableProperty] private string _offloadPreflightDriftWarning = string.Empty;

        public bool IsOffloadPreflightRenamesTab => OffloadPreflightTabIndex == 0;
        public bool IsOffloadPreflightSkippedTab => OffloadPreflightTabIndex == 1;
        public bool IsOffloadPreflightIgnoredTab => OffloadPreflightTabIndex == 2;
        public bool IsOffloadPreflightFoldersTab => OffloadPreflightTabIndex == 3;
        public bool HasOffloadPreflightDriftWarning => !string.IsNullOrWhiteSpace(OffloadPreflightDriftWarning);

        public string OffloadPreflightTitle => ActiveOffloadPlan == null
            ? "Preflight"
            : $"Preflight · {ActiveOffloadPlan.SourceDisplayName} → {ActiveOffloadPlan.OnlineDestinationCount} destination(s)";

        public string OffloadPreflightRenamesTabLabel => $"Renames ({ActiveOffloadPlan?.Renames.Count ?? 0})";
        public string OffloadPreflightSkippedTabLabel => $"Skipped ({ActiveOffloadPlan?.SkippedCount ?? 0})";
        public string OffloadPreflightIgnoredTabLabel => $"Ignored ({ActiveOffloadPlan?.IgnoredCount ?? 0})";
        public string OffloadPreflightFoldersTabLabel => $"Folders ({ActiveOffloadPlan?.Folders.Count ?? 0})";

        public bool ShowOffloadOnlineOnlyConfirmation =>
            ActiveOffloadPlan != null &&
            ActiveOffloadPlan.HasOfflineTargets &&
            ActiveOffloadPlan.HasAnyOnlineTarget;

        public bool CanConfirmOffloadPreflight =>
            ActiveOffloadPlan != null &&
            ActiveOffloadPlan.CanConfirm(OffloadPreflightConfirmOnlineOnly);

        // Board 21/22 Right-Hand "Ready to offload" summary card lines
        public bool CanOpenOffloadPreflight =>
            HasRealActiveProject &&
            HasOffloadSource &&
            OffloadDestinationChecks.Any(d => d.IsOnline);

        public string ReadySourceLine => HasOffloadSource
            ? (string.IsNullOrWhiteSpace(OffloadSourceSummary) ? OffloadSourcePath : OffloadSourceSummary)
            : "Drop or browse a camera card to begin";

        public string ReadyTargetsLine
        {
            get
            {
                int total = OffloadDestinationChecks.Count;
                int online = OffloadDestinationChecks.Count(d => d.IsOnline);
                if (total == 0) return "No backup targets configured in Project Settings";
                return online == total
                    ? $"All {total} backup target(s) online and ready"
                    : $"{online} of {total} backup target(s) online";
            }
        }

        public string ReadyVerifyLine => $"{OffloadVerificationMode} · {OffloadVerifyTimingChipText}";

        public string ReadyNamingLine => string.IsNullOrWhiteSpace(OffloadResolvedPreview)
            ? "Configure folder structure in Project Settings"
            : $"{OffloadResolvedPreview} ({OffloadRenameRulesBadgeText})";

        public string ReadyPostActionsLine
        {
            get
            {
                var parts = new List<string>();
                if (OffloadAutoGenerateProxies) parts.Add(OffloadAutoProxyQueueToCloud ? "Auto-Proxy + Cloud" : "Auto-Proxy");
                if (OffloadFakeFormatBeforeEject) parts.Add("Fake-Format");
                if (OffloadAutoEjectSource) parts.Add("Auto-Eject");
                return parts.Count > 0 ? string.Join(" · ", parts) : "No post-offload actions";
            }
        }

        public string ReadySafetyCaption
        {
            get
            {
                if (!HasRealActiveProject) return "Select or create a project in the top bar first.";
                if (!HasOffloadSource) return "Drop a camera card or click Browse to enable Preflight.";
                if (!OffloadDestinationChecks.Any(d => d.IsOnline)) return "Connect at least one project backup drive to continue.";
                if (HasOffloadPreFlightError && !string.IsNullOrWhiteSpace(OffloadPreFlightError)) return OffloadPreFlightError;
                return "Opens mandatory Preflight preview before copying a single byte.";
            }
        }

        partial void OnOffloadPreflightTabIndexChanged(int value)
        {
            OnPropertyChanged(nameof(IsOffloadPreflightRenamesTab));
            OnPropertyChanged(nameof(IsOffloadPreflightSkippedTab));
            OnPropertyChanged(nameof(IsOffloadPreflightIgnoredTab));
            OnPropertyChanged(nameof(IsOffloadPreflightFoldersTab));
        }

        partial void OnOffloadPreflightConfirmOnlineOnlyChanged(bool value)
        {
            OnPropertyChanged(nameof(CanConfirmOffloadPreflight));
        }

        partial void OnOffloadPreflightDriftWarningChanged(string value)
        {
            OnPropertyChanged(nameof(HasOffloadPreflightDriftWarning));
        }

        partial void OnActiveOffloadPlanChanged(OffloadExecutionPlan? value)
        {
            OnPropertyChanged(nameof(OffloadPreflightTitle));
            OnPropertyChanged(nameof(OffloadPreflightRenamesTabLabel));
            OnPropertyChanged(nameof(OffloadPreflightSkippedTabLabel));
            OnPropertyChanged(nameof(OffloadPreflightIgnoredTabLabel));
            OnPropertyChanged(nameof(OffloadPreflightFoldersTabLabel));
            OnPropertyChanged(nameof(ShowOffloadOnlineOnlyConfirmation));
            OnPropertyChanged(nameof(CanConfirmOffloadPreflight));
        }

        public void NotifyOffloadReadySummaryChanged()
        {
            OnPropertyChanged(nameof(CanOpenOffloadPreflight));
            OnPropertyChanged(nameof(ReadySourceLine));
            OnPropertyChanged(nameof(ReadyTargetsLine));
            OnPropertyChanged(nameof(ReadyVerifyLine));
            OnPropertyChanged(nameof(ReadyNamingLine));
            OnPropertyChanged(nameof(ReadyPostActionsLine));
            OnPropertyChanged(nameof(ReadySafetyCaption));
        }

        [RelayCommand]
        private void SelectOffloadPreflightTab(string? tabStr)
        {
            if (int.TryParse(tabStr, out int idx))
            {
                OffloadPreflightTabIndex = idx;
            }
        }

        [RelayCommand]
        private async Task OpenOffloadPreflightModalAsync()
        {
            if (!HasRealActiveProject || !HasOffloadSource)
            {
                ShowGlobalStatus("Select a project and camera card source before running Preflight.");
                return;
            }

            await RunOffloadPreFlightAsync();
            var input = BuildCurrentOffloadPlanInput();
            ActiveOffloadPlan = OffloadExecutionPlanBuilder.Build(input);
            OffloadPreflightConfirmOnlineOnly = false;
            OffloadPreflightDriftWarning = string.Empty;
            OffloadPreflightTabIndex = 0;
            IsOffloadPreflightModalOpen = true;
            NotifyOffloadReadySummaryChanged();
        }

        [RelayCommand]
        private void CancelOffloadPreflightModal()
        {
            IsOffloadPreflightModalOpen = false;
            OffloadPreflightDriftWarning = string.Empty;
        }

        [RelayCommand]
        private async Task ConfirmAndStartOffloadFromPreflightAsync()
        {
            if (ActiveOffloadPlan == null || !CanConfirmOffloadPreflight) return;

            // Plan-Integrity Guarantee: re-verify live world fingerprint matches the reviewed PlanHash
            await RunOffloadPreFlightAsync();
            var liveInput = BuildCurrentOffloadPlanInput();
            string liveHash = OffloadExecutionPlanBuilder.ComputeWorldFingerprint(liveInput);

            if (!string.Equals(liveHash, ActiveOffloadPlan.PlanHash, StringComparison.Ordinal))
            {
                ActiveOffloadPlan = OffloadExecutionPlanBuilder.Build(liveInput);
                OffloadPreflightConfirmOnlineOnly = false;
                OffloadPreflightDriftWarning =
                    "Source files, naming rules, or drive status changed since you opened Preflight. Please review the updated plan before starting.";
                return;
            }

            bool partialTargetNote = ActiveOffloadPlan.HasOfflineTargets && OffloadPreflightConfirmOnlineOnly;
            IsOffloadPreflightModalOpen = false;
            OffloadPreflightDriftWarning = string.Empty;

            // Auto-open the Bottom Jobs Drawer so live progress is immediately visible (Board 21)
            IsJobsPanelOpen = true;
            JobsPanelTabIndex = 0;

            if (partialTargetNote)
            {
                ShowGlobalStatus($"Starting offload to {ActiveOffloadPlan.OnlineDestinationCount} of {ActiveOffloadPlan.TotalDestinationCount} online targets (noted in Daily Report).");
            }

            await StartOffloadAsync();
        }

        private OffloadPlanBuildInput BuildCurrentOffloadPlanInput()
        {
            var pf = _lastOffloadPreFlightResult;

            // Gather ignored files preview if hidden/system ignore is active
            var ignored = new List<OffloadPlanIgnoredRow>();
            if (OffloadIgnoreHiddenFiles && Directory.Exists(OffloadSourcePath))
            {
                try
                {
                    foreach (var path in Directory.EnumerateFiles(OffloadSourcePath, "*", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileName(path);
                        bool isHidden = false;
                        try
                        {
                            var attr = File.GetAttributes(path);
                            isHidden = (attr & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                        }
                        catch { }

                        if (isHidden || name.StartsWith(".") ||
                            name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase))
                        {
                            string rel = Path.GetRelativePath(OffloadSourcePath, path);
                            ignored.Add(new OffloadPlanIgnoredRow(rel, "Hidden / system file"));
                            if (ignored.Count >= 200) break;
                        }
                    }
                }
                catch { }
            }

            // Gather skipped duplicate preview rows from last preflight scan
            var skipped = new List<OffloadPlanSkippedRow>();
            if (pf != null && pf.ExactMatchingFilesOnTarget > 0)
            {
                skipped.Add(new OffloadPlanSkippedRow(
                    $"{pf.ExactMatchingFilesOnTarget} verified identical clip(s)",
                    "Destination target(s)",
                    "Already backed up (size & hash match)",
                    "—"));
            }

            bool cardRecognized = !string.IsNullOrWhiteSpace(OffloadDetectedCameraText);
            string displayName = string.IsNullOrWhiteSpace(OffloadCameraLabel)
                ? Path.GetFileName(OffloadSourcePath.TrimEnd('\\', '/'))
                : $"{OffloadCameraLabel}{OffloadRollLabel}";

            return new OffloadPlanBuildInput
            {
                SourcePath = OffloadSourcePath,
                SourceDisplayName = displayName,
                CameraLabel = OffloadCameraLabel,
                RollLabel = OffloadRollLabel,
                ResolvedRelativeSubfolder = OffloadResolvedPreview,
                VerificationMode = OffloadVerificationMode,
                VerificationTiming = OffloadVerificationTiming,
                IgnoreHiddenFiles = OffloadIgnoreHiddenFiles,
                AutoGenerateProxies = OffloadAutoGenerateProxies,
                AutoQueueCloud = OffloadAutoProxyQueueToCloud,
                FakeFormatBeforeEject = OffloadFakeFormatBeforeEject,
                AutoEjectSource = OffloadAutoEjectSource,
                CardRecognizedBySerial = cardRecognized,
                SlotsMatchHardwareIds = true,
                SelectedFiles = OffloadSelectableFiles.ToList(),
                IgnoredFiles = ignored,
                SkippedFiles = skipped,
                Destinations = OffloadDestinationChecks.ToList(),
                RenameRules = OffloadRenameRules.ToList()
            };
        }
    }
}
