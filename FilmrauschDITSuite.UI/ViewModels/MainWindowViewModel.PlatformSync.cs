using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.Platform;
using FilmrauschDITSuite.IO.Reporting;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- PLATFORM SYNC v2.0 (dit.filmrausch-production.com/api/v1/platform/*) ---

        [ObservableProperty] private string _editPlatformPairingCode = string.Empty;
        [ObservableProperty] private bool _isPlatformPaired;
        [ObservableProperty] private string _platformPairedTitle = string.Empty;
        [ObservableProperty] private string _platformPairedOrganization = string.Empty;
        [ObservableProperty] private string _platformDriveStatusText = string.Empty;
        [ObservableProperty] private bool _editPlatformAutoUploadReports = true;
        [ObservableProperty] private string _platformSyncStatusMessage = string.Empty;
        [ObservableProperty] private bool _isPlatformSyncBusy;

        public bool HasPlatformSyncStatusMessage => !string.IsNullOrWhiteSpace(PlatformSyncStatusMessage);
        public bool IsActiveProjectPlatformPaired => ActiveProject?.PlatformLink?.IsPaired == true && !string.IsNullOrWhiteSpace(ActiveProject.PlatformLink.ProjectPublicId);

        partial void OnPlatformSyncStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasPlatformSyncStatusMessage));

        partial void OnEditPlatformAutoUploadReportsChanged(bool value)
        {
            if (ActiveProject?.PlatformLink != null && ActiveProject.PlatformLink.IsPaired)
            {
                ActiveProject.PlatformLink.AutoUploadDailyReports = value;
                _stateManager.SaveProjects(Projects.Where(p => !IsNoProject(p)).ToList());
            }
        }

        public void RefreshPlatformLinkStateFromProject(DitProject? project)
        {
            var link = project?.PlatformLink;
            if (link != null && link.IsPaired && !string.IsNullOrWhiteSpace(link.ProjectPublicId))
            {
                IsPlatformPaired = true;
                PlatformPairedTitle = string.IsNullOrWhiteSpace(link.ProjectTitle) ? project!.Name : link.ProjectTitle;
                PlatformPairedOrganization = link.OrganizationName;
                PlatformDriveStatusText = link.DriveConnected ? "Google Drive connected" : "Google Drive not connected on Web Platform";
                EditPlatformAutoUploadReports = link.AutoUploadDailyReports;
            }
            else
            {
                IsPlatformPaired = false;
                PlatformPairedTitle = string.Empty;
                PlatformPairedOrganization = string.Empty;
                PlatformDriveStatusText = string.Empty;
                EditPlatformAutoUploadReports = true;
            }
            PlatformSyncStatusMessage = string.Empty;
            OnPropertyChanged(nameof(IsActiveProjectPlatformPaired));
        }

        [RelayCommand]
        private async Task PairWithWebPlatformAsync()
        {
            if (ActiveProject == null || IsNoProject(ActiveProject) || IsPlatformSyncBusy) return;
            string code = PlatformSyncClient.NormalizePairingCode(EditPlatformPairingCode);
            if (code.Length < 6)
            {
                PlatformSyncStatusMessage = "Enter the 8-character pairing code from your project dashboard on dit.filmrausch-production.com.";
                return;
            }

            IsPlatformSyncBusy = true;
            PlatformSyncStatusMessage = "Registering device & pairing with dit.filmrausch-production.com...";
            try
            {
                var identity = _stateManager.LoadOrCreateDeviceIdentity();
                using var client = new PlatformSyncClient(identity);

                var res = await client.PairDeviceAsync(code, ActiveProject.ProjectId, ActiveProject.Name, AppVersionDisplay);
                if (!res.IsSuccess || res.Data == null)
                {
                    PlatformSyncStatusMessage = $"Pairing failed ({res.ErrorCode}): {res.ErrorMessage}";
                    return;
                }

                ActiveProject.PlatformLink = new ProjectPlatformLinkState
                {
                    IsPaired = true,
                    OrganizationPublicId = res.Data.OrganizationPublicId,
                    OrganizationName = res.Data.OrganizationName,
                    ProjectPublicId = res.Data.ProjectPublicId,
                    ProjectTitle = res.Data.ProjectTitle,
                    DriveConnected = res.Data.DriveConnected,
                    AutoUploadDailyReports = EditPlatformAutoUploadReports,
                    LinkedUtc = DateTime.UtcNow
                };
                _stateManager.SaveProjects(Projects.Where(p => !IsNoProject(p)).ToList());
                EditPlatformPairingCode = string.Empty;

                // Immediately pull shoot days & crew context after pairing!
                var ctx = await client.PullProjectContextAsync(res.Data.ProjectPublicId);
                int daysSynced = 0;
                if (ctx.IsSuccess && ctx.Data != null)
                {
                    daysSynced = PlatformSyncClient.ApplyContextToProject(ActiveProject, ctx.Data);
                    _stateManager.SaveProjects(Projects.Where(p => !IsNoProject(p)).ToList());
                    PopulateProjectEditorFields(ActiveProject);
                }

                RefreshPlatformLinkStateFromProject(ActiveProject);
                PlatformSyncStatusMessage = $"Paired with '{res.Data.ProjectTitle}' ({res.Data.OrganizationName})" +
                    (daysSynced > 0 ? $" · synced {daysSynced} shoot day(s) & crew." : ".");
                ShowGlobalStatus(PlatformSyncStatusMessage);
            }
            catch (Exception ex)
            {
                PlatformSyncStatusMessage = $"Pairing error: {ex.Message}";
            }
            finally
            {
                IsPlatformSyncBusy = false;
            }
        }

        [RelayCommand]
        private async Task PullWebPlatformContextAsync()
        {
            if (ActiveProject?.PlatformLink == null || !ActiveProject.PlatformLink.IsPaired || IsPlatformSyncBusy) return;

            IsPlatformSyncBusy = true;
            PlatformSyncStatusMessage = "Pulling shoot days & crew from dit.filmrausch-production.com...";
            try
            {
                var identity = _stateManager.LoadOrCreateDeviceIdentity();
                using var client = new PlatformSyncClient(identity, ActiveProject.PlatformLink.ServerBaseUrl);

                var ctx = await client.PullProjectContextAsync(ActiveProject.PlatformLink.ProjectPublicId);
                if (!ctx.IsSuccess || ctx.Data == null)
                {
                    PlatformSyncStatusMessage = $"Context sync failed ({ctx.ErrorCode}): {ctx.ErrorMessage}";
                    return;
                }

                int daysSynced = PlatformSyncClient.ApplyContextToProject(ActiveProject, ctx.Data);
                _stateManager.SaveProjects(Projects.Where(p => !IsNoProject(p)).ToList());
                PopulateProjectEditorFields(ActiveProject);
                RefreshPlatformLinkStateFromProject(ActiveProject);

                PlatformSyncStatusMessage = $"Synced {daysSynced} shoot day(s) and key crew from '{ActiveProject.PlatformLink.ProjectTitle}'.";
                ShowGlobalStatus(PlatformSyncStatusMessage);
            }
            catch (Exception ex)
            {
                PlatformSyncStatusMessage = $"Context sync error: {ex.Message}";
            }
            finally
            {
                IsPlatformSyncBusy = false;
            }
        }

        [RelayCommand]
        private async Task UnlinkWebPlatformAsync()
        {
            if (ActiveProject?.PlatformLink == null || !ActiveProject.PlatformLink.IsPaired || IsPlatformSyncBusy) return;

            bool ok = await Views.ConfirmActionDialog.ShowAsync(
                $"Unlink '{ActiveProject.PlatformLink.ProjectTitle}'?",
                "Disconnect this workstation from the Web Production Platform project? Local footage, settings, and history are kept intact.",
                "Unlink Project");
            if (!ok) return;

            IsPlatformSyncBusy = true;
            try
            {
                var identity = _stateManager.LoadOrCreateDeviceIdentity();
                using var client = new PlatformSyncClient(identity, ActiveProject.PlatformLink.ServerBaseUrl);
                await client.UnlinkDeviceAsync(ActiveProject.PlatformLink.ProjectPublicId);

                ActiveProject.PlatformLink = null;
                _stateManager.SaveProjects(Projects.Where(p => !IsNoProject(p)).ToList());
                RefreshPlatformLinkStateFromProject(ActiveProject);
                PlatformSyncStatusMessage = "Unlinked from Web Production Platform.";
                ShowGlobalStatus(PlatformSyncStatusMessage);
            }
            catch (Exception ex)
            {
                PlatformSyncStatusMessage = $"Unlink error: {ex.Message}";
            }
            finally
            {
                IsPlatformSyncBusy = false;
            }
        }

        [RelayCommand]
        private async Task UploadDailyPdfToPlatformAsync()
        {
            if (ActiveProject?.PlatformLink == null || !ActiveProject.PlatformLink.IsPaired)
            {
                ShowReportsBanner("Pair this project with dit.filmrausch-production.com in Project Settings → Sharing first.");
                return;
            }

            var selected = TransferHistory.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0) selected = TransferHistory.ToList();
            if (selected.Count == 0)
            {
                ShowReportsBanner("No transfer runs selected to upload.");
                return;
            }

            IsExportingReport = true;
            string safeName = new string((ActiveProject.Name ?? "Project").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
            string tempPdf = Path.Combine(
                Path.GetTempPath(),
                $"{safeName}_Day{ActiveProject.ShootDayNumber:D2}_{ActiveProject.ActiveShootDayDateIso}_DIT_Report.pdf");

            try
            {
                ShowReportsBanner("Generating Daily PDF Report for Web Platform upload...");
                var opts = new DailyReportOptions
                {
                    ProjectName = ActiveProject.Name ?? "Project",
                    ShootDayDisplay = ActiveProject.ShootDayDisplay,
                    ShootDateDisplay = ActiveProject.ActiveShootDayDateDisplay,
                    ProductionCompany = ActiveProject.ProductionCompany,
                    Client = ActiveProject.Client,
                    Director = ActiveProject.Director,
                    Cinematographer = ActiveProject.Cinematographer,
                    DitOperator = !string.IsNullOrWhiteSpace(ActiveProject.DitOperator) ? ActiveProject.DitOperator : OperatorName,
                    CustomLogoPath = ActiveProject.CustomLogoPath,
                    IncludeFileDetails = ReportIncludeFileDetails,
                    IncludeFourFrameStrips = ReportIncludeFourFrameStrips,
                    StripFrameCount = Math.Clamp((int)Math.Round(ReportStripFrameCount ?? 4m), 1, 12),
                    DensityMode = ReportUseCompactTablePdf ? ReportDensityMode.CompactTable : ReportDensityMode.CompactWithStrips
                };

                await Task.Run(() => _reportExporter.ExportDailyPdf(selected, opts, tempPdf));
                await TryUploadExportedPdfToPlatformAsync(selected, tempPdf, explicitUserAction: true);
            }
            catch (Exception ex)
            {
                ShowReportsBanner($"Platform upload failed: {ex.Message}");
            }
            finally
            {
                IsExportingReport = false;
                try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
            }
        }

        public async Task TryUploadExportedPdfToPlatformAsync(
            IReadOnlyList<TransferRecord> records,
            string pdfPath,
            bool explicitUserAction = false)
        {
            var proj = ActiveProject;
            var link = proj?.PlatformLink;
            if (proj == null || link == null || !link.IsPaired || string.IsNullOrWhiteSpace(link.ProjectPublicId))
                return;

            if (!explicitUserAction && !link.AutoUploadDailyReports)
                return;

            try
            {
                ShowGlobalStatus($"Uploading Daily PDF Report to '{link.ProjectTitle}' on dit.filmrausch-production.com...");
                var identity = _stateManager.LoadOrCreateDeviceIdentity();
                using var client = new PlatformSyncClient(identity, link.ServerBaseUrl);

                var meta = PlatformSyncClient.BuildReportMetadata(records, proj, pdfPath, OperatorName, AppVersionDisplay);
                var res = await client.UploadDailyReportAsync(link.ProjectPublicId, meta, pdfPath);

                if (res.IsSuccess && res.Data != null)
                {
                    link.LastReportUploadUtc = DateTime.UtcNow;
                    link.DriveConnected = string.Equals(res.Data.DriveStatus, "uploaded", StringComparison.OrdinalIgnoreCase);
                    _stateManager.SaveProjects(Projects.Where(p => !IsNoProject(p)).ToList());

                    string msg = string.Equals(res.Data.DriveStatus, "uploaded", StringComparison.OrdinalIgnoreCase)
                        ? $"Uploaded Daily PDF to '{link.ProjectTitle}' (Google Drive synced)."
                        : $"Uploaded report metrics to '{link.ProjectTitle}' (Google Drive not connected on Web Platform yet).";
                    Dispatcher.UIThread.Post(() =>
                    {
                        ShowReportsBanner(msg);
                        ShowGlobalStatus(msg);
                    });
                }
                else
                {
                    string err = $"Platform PDF upload failed ({res.ErrorCode}): {res.ErrorMessage}";
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (explicitUserAction) ShowReportsBanner(err);
                        ShowGlobalStatus(err);
                    });
                }
            }
            catch (Exception ex)
            {
                if (explicitUserAction)
                    Dispatcher.UIThread.Post(() => ShowReportsBanner($"Platform upload error: {ex.Message}"));
            }
        }

        private void PopulateProjectEditorFields(DitProject project)
        {
            EditProjectProduction = project.ProductionCompany;
            EditProjectDirector = project.Director;
            EditProjectDop = project.Cinematographer;
        }
    }
}
