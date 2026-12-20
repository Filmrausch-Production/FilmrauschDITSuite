using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.UI.Views;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- PHASE 1 & SECTION 7/8: APP SHELL, UNIFIED COMBINED JOBS DOCK & CONFIG MODAL ---

        private readonly MonotonicEtaTracker _combinedDockEtaTracker = new();

        [ObservableProperty] private bool _isHardwarePanelCollapsed;
        [ObservableProperty] private bool _isNavRailCompact;

        // Combined byte-weighted dock telemetry (single source of truth across all running jobs!)
        [ObservableProperty] private double _dockCombinedPercent;
        [ObservableProperty] private string _dockCombinedPercentLabel = "0%";
        [ObservableProperty] private string _dockCombinedBytesLabel = string.Empty;
        [ObservableProperty] private string _dockCombinedSpeedLabel = string.Empty;
        [ObservableProperty] private string _dockCombinedEtaLabel = string.Empty;
        [ObservableProperty] private string _dockCombinedEtaTooltip = string.Empty;
        [ObservableProperty] private string _dockCombinedStatusHint = string.Empty;
        [ObservableProperty] private bool _dockIsScanningIndeterminate;

        public bool HasDockCombinedStatusHint => !string.IsNullOrWhiteSpace(DockCombinedStatusHint);

        private bool _hardwarePanelAutoCollapsed;

        public string HardwareCollapseGlyph => IsHardwarePanelCollapsed ? "»" : "«";
        public string JobsDrawerToggleGlyph => IsJobsPanelOpen ? "Close ▾" : "Open ▴";
        public double NavRailWidth => IsNavRailCompact ? 64 : 84;

        partial void OnIsNavRailCompactChanged(bool value) => OnPropertyChanged(nameof(NavRailWidth));
        partial void OnDockCombinedStatusHintChanged(string value) => OnPropertyChanged(nameof(HasDockCombinedStatusHint));

        public int RunningJobsCount => RunningJobsList.Count;
        public int QueuedJobsCount => PipelineQueue.Count;
        public int DoneJobsCount => DoneJobsList.Count;

        public string CloudFooterSummary =>
            ConnectedRcloneRemotes.Count > 0
                ? $"Cloud · {ConnectedRcloneRemotes.Count} connected"
                : CloudTargets.Count > 0
                    ? $"Cloud · {CloudTargets.Count} target(s)"
                    : "Cloud · Not connected";

        partial void OnIsHardwarePanelCollapsedChanged(bool value)
        {
            OnPropertyChanged(nameof(HardwareCollapseGlyph));
        }

        [RelayCommand]
        private void ToggleHardwarePanel()
        {
            _hardwarePanelAutoCollapsed = false;
            IsHardwarePanelCollapsed = !IsHardwarePanelCollapsed;
        }

        [RelayCommand]
        private void OpenTransferConfigModal(SyncJob? job)
        {
            if (job == null) return;
            var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            var dlg = new TransferConfigDialog(job, AppVersionDisplay);
            if (owner != null)
                dlg.ShowDialog(owner);
            else
                dlg.Show();
        }

        public void RefreshCombinedDockTelemetry()
        {
            var snapshots = RunningJobsList.Select(j => j.ToTelemetrySnapshot()).ToList();
            string? singleEta = RunningJobsList.Count == 1 ? RunningJobsList[0].LiveEtaLabel : null;
            string? singleClock = RunningJobsList.Count == 1 ? RunningJobsList[0].LiveEtaClockTooltip : null;

            var combined = CombinedProgressCalculator.Compute(
                snapshots,
                _combinedDockEtaTracker,
                DateTimeOffset.UtcNow,
                singleEta,
                singleClock);

            DockCombinedPercent = combined.CombinedPercentage;
            DockIsScanningIndeterminate = combined.RunningCount > 0 && combined.TotalBytesWork <= 0;
            DockCombinedPercentLabel = DockIsScanningIndeterminate ? "Scanning" : $"{Math.Round(combined.CombinedPercentage):0}%";
            DockCombinedBytesLabel = combined.BytesSummaryLabel;
            DockCombinedSpeedLabel = combined.CombinedSpeedMBps > 0.05 ? $"{combined.CombinedSpeedMBps:0.0} MB/s" : string.Empty;
            DockCombinedEtaLabel = combined.EtaLabel;
            DockCombinedEtaTooltip = combined.FinishClockTooltip;

            var hintParts = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(combined.StatusHintLabel)) hintParts.Add(combined.StatusHintLabel);
            if (PipelineQueue.Count > 0) hintParts.Add($"+{PipelineQueue.Count} queued");
            DockCombinedStatusHint = string.Join(" · ", hintParts);
        }

        public void ApplyResponsiveWindowWidth(double width)
        {
            if (width <= 0 || double.IsNaN(width)) return;

            IsNavRailCompact = width < 1140;

            if (width < 1280 && !IsHardwarePanelCollapsed)
            {
                _hardwarePanelAutoCollapsed = true;
                IsHardwarePanelCollapsed = true;
            }
            else if (width >= 1280 && _hardwarePanelAutoCollapsed && IsHardwarePanelCollapsed)
            {
                _hardwarePanelAutoCollapsed = false;
                IsHardwarePanelCollapsed = false;
            }
        }

        public void NotifyShellJobCountsChanged()
        {
            OnPropertyChanged(nameof(RunningJobsCount));
            OnPropertyChanged(nameof(QueuedJobsCount));
            OnPropertyChanged(nameof(DoneJobsCount));
            OnPropertyChanged(nameof(JobsDrawerToggleGlyph));
            OnPropertyChanged(nameof(CloudFooterSummary));
            RefreshCombinedDockTelemetry();
        }
    }
}
