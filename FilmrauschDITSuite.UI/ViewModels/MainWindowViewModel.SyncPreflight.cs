using System;
using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- PHASE 4: BOARD 24 MANDATORY SYNC PREFLIGHT MODAL ---

        [ObservableProperty] private bool _isSyncPreflightModalOpen;
        [ObservableProperty] private bool _syncPreflightShowDeletionsOnly;
        [ObservableProperty] private bool _syncPreflightReviewedDeletions;
        [ObservableProperty] private string _syncPreflightSubtitle = "Review every file operation before sync starts. Deletions are always listed first.";

        public ObservableCollection<MultiSyncActionItem> SyncPreflightSortedActions { get; } = new();

        public string SyncPreflightTitle => ActiveDryRunProfile == null
            ? "Sync Preflight"
            : $"Sync Preflight · {ActiveDryRunProfile.Name}";

        public bool SyncPreflightHasDeletions => (ActiveDryRunPlan?.DeleteCount ?? 0) > 0;

        public string SyncPreflightDeletionBannerText =>
            $"This sync will delete {ActiveDryRunPlan?.DeleteCount ?? 0} file(s) or folder(s). Review every red DELETE row before continuing.";

        public string SyncPreflightReviewCheckboxText =>
            $"I reviewed the {ActiveDryRunPlan?.DeleteCount ?? 0} deletion(s) listed above";

        public string SyncPreflightShowDeletionsBtnText =>
            SyncPreflightShowDeletionsOnly ? "Show all actions" : "Show only deletions";

        public bool CanConfirmSyncPreflight =>
            ActiveDryRunProfile != null &&
            ActiveDryRunPlan != null &&
            ActiveDryRunPlan.CanExecute &&
            (!SyncPreflightHasDeletions || SyncPreflightReviewedDeletions);

        partial void OnSyncPreflightShowDeletionsOnlyChanged(bool value)
        {
            OnPropertyChanged(nameof(SyncPreflightShowDeletionsBtnText));
            RefreshSyncPreflightSortedList();
        }

        partial void OnSyncPreflightReviewedDeletionsChanged(bool value)
        {
            OnPropertyChanged(nameof(CanConfirmSyncPreflight));
        }

        public void OpenBoard24SyncPreflight(SyncProfile profile, MultiSyncPlan plan, string? contextLabel = null)
        {
            ActiveDryRunProfile = profile;
            ActiveDryRunPlan = plan;
            SyncPreflightShowDeletionsOnly = false;
            SyncPreflightReviewedDeletions = false;
            SyncPreflightSubtitle = string.IsNullOrWhiteSpace(contextLabel)
                ? "Review every planned operation before syncing. Deletions are always listed first."
                : $"{contextLabel} — review every planned operation before syncing.";

            RefreshSyncPreflightSortedList();
            OnPropertyChanged(nameof(SyncPreflightTitle));
            OnPropertyChanged(nameof(SyncPreflightHasDeletions));
            OnPropertyChanged(nameof(SyncPreflightDeletionBannerText));
            OnPropertyChanged(nameof(SyncPreflightReviewCheckboxText));
            OnPropertyChanged(nameof(CanConfirmSyncPreflight));
            IsSyncPreflightModalOpen = true;
        }

        private void RefreshSyncPreflightSortedList()
        {
            SyncPreflightSortedActions.Clear();
            if (ActiveDryRunPlan == null) return;
            foreach (var item in ActiveDryRunPlan.GetActionsSortedDeletionsFirst(SyncPreflightShowDeletionsOnly))
            {
                SyncPreflightSortedActions.Add(item);
            }
        }

        [RelayCommand]
        private void ToggleSyncPreflightDeletionsOnly()
        {
            SyncPreflightShowDeletionsOnly = !SyncPreflightShowDeletionsOnly;
        }

        [RelayCommand]
        private void CancelSyncPreflightModal()
        {
            IsSyncPreflightModalOpen = false;
            SyncPreflightReviewedDeletions = false;
        }

        [RelayCommand]
        private void ConfirmAndRunSyncFromPreflight()
        {
            if (!CanConfirmSyncPreflight || ActiveDryRunProfile == null || ActiveDryRunPlan == null)
                return;

            var profile = ActiveDryRunProfile;
            var plan = ActiveDryRunPlan;
            IsSyncPreflightModalOpen = false;
            SyncPreflightReviewedDeletions = false;

            // Open Bottom Jobs Drawer so live sync progress is immediately visible
            IsJobsPanelOpen = true;
            JobsPanelTabIndex = 0;

            EnqueueMultiFolderSync(profile, plan);
            AdvanceDryRunQueueOrClose();
        }

        [RelayCommand]
        private void ExportSyncPreflightCsv()
        {
            if (ActiveDryRunProfile == null || ActiveDryRunPlan == null) return;
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "FilmrauschDITSuite",
                    "SyncPlans");
                Directory.CreateDirectory(dir);

                string safeName = string.Concat(ActiveDryRunProfile.Name.Split(Path.GetInvalidFileNameChars())).Trim();
                if (string.IsNullOrWhiteSpace(safeName)) safeName = "SyncProfile";
                string filePath = Path.Combine(dir, $"{safeName}_Plan_{DateTime.Now:yyyy-MM-dd_HHmmss}.csv");

                File.WriteAllText(filePath, ActiveDryRunPlan.ExportToCsv(), System.Text.Encoding.UTF8);
                ShowGlobalStatus($"Exported Sync Preflight plan CSV: {filePath}");
            }
            catch (Exception ex)
            {
                ShowGlobalStatus($"Could not export Sync Preflight CSV: {ex.Message}");
            }
        }
    }
}
