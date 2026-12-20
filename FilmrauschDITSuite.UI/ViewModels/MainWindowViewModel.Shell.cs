using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- PHASE 1: APP SHELL STATE (Boards 21 & 22) ---

        [ObservableProperty] private bool _isHardwarePanelCollapsed;
        [ObservableProperty] private bool _isNavRailCompact;

        private bool _hardwarePanelAutoCollapsed;

        public string HardwareCollapseGlyph => IsHardwarePanelCollapsed ? "»" : "«";
        public string JobsDrawerToggleGlyph => IsJobsPanelOpen ? "▾" : "▴";
        public double NavRailWidth => IsNavRailCompact ? 64 : 84;

        partial void OnIsNavRailCompactChanged(bool value) => OnPropertyChanged(nameof(NavRailWidth));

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
        }
    }
}
