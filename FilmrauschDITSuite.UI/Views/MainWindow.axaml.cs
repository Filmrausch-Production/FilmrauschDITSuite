using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.UI.ViewModels;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class MainWindow : Window
    {
        private const string VolumeDragPrefix = "FILMRAUSCH_VOLUME|";

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Point { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Win32Point lpPoint);

        private MainWindowViewModel? _subscribedVm;
        private bool _isDialogOpen;
        public bool AllowExplicitClose { get; set; }

        // Drag initiation & 60fps ghost tracking state
        private VolumeEntity? _pressedVolume;
        private PointerPressedEventArgs? _lastPressArgs;
        private Point _pressOrigin;
        private bool _isDraggingVolume;
        private DispatcherTimer? _ghostTrackTimer;

        public MainWindow()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
            Closing += OnMainWindowClosing;
            Closed += OnMainWindowClosed;
            SizeChanged += (_, e) => _subscribedVm?.ApplyResponsiveWindowWidth(e.NewSize.Width);
            KeyDown += OnMainWindowKeyDown;

            // Tunnel DragOver at the Window root so the floating ghost card tracks the cursor
            // smoothly over EVERY control (volume cards, dropzone, empty workspace)
            AddHandler(DragDrop.DragOverEvent, RootWindow_DragOver, RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        private void OnDataContextChanged(object? sender, EventArgs e)
        {
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenSettings -= OpenSettingsDialog;
                _subscribedVm.RequestOpenProjectEditor -= OpenProjectEditorDialog;
            }

            _subscribedVm = DataContext as MainWindowViewModel;
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenSettings += OpenSettingsDialog;
                _subscribedVm.RequestOpenProjectEditor += OpenProjectEditorDialog;
            }
        }

        private IBrush GetThemeBrush(string resourceKey, string fallbackHex)
        {
            if (this.TryFindResource(resourceKey, ActualThemeVariant, out var res) && res is IBrush b)
                return b;
            return Brush.Parse(fallbackHex);
        }

        private void OnMainWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (_subscribedVm == null) return;

            if (_subscribedVm.IsSyncPreflightModalOpen)
            {
                if (e.Key == Key.Escape)
                {
                    _subscribedVm.CancelSyncPreflightModalCommand.Execute(null);
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter && _subscribedVm.CanConfirmSyncPreflight)
                {
                    _subscribedVm.ConfirmAndRunSyncFromPreflightCommand.Execute(null);
                    e.Handled = true;
                }
                return;
            }

            if (_subscribedVm.IsOffloadPreflightModalOpen)
            {
                if (e.Key == Key.Escape)
                {
                    _subscribedVm.CancelOffloadPreflightModalCommand.Execute(null);
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter && _subscribedVm.CanConfirmOffloadPreflight)
                {
                    _subscribedVm.ConfirmAndStartOffloadFromPreflightCommand.Execute(null);
                    e.Handled = true;
                }
                return;
            }

            if (_subscribedVm.IsOffloadViewVisible &&
                e.Key == Key.Enter &&
                e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
                _subscribedVm.CanOpenOffloadPreflight)
            {
                _subscribedVm.OpenOffloadPreflightModalCommand.Execute(null);
                e.Handled = true;
            }
        }

        private async void OpenSettingsDialog()
        {
            if (_isDialogOpen || DataContext is not MainWindowViewModel vm) return;

            _isDialogOpen = true;
            try
            {
                var settingsWindow = new SettingsWindow { DataContext = vm };
                await settingsWindow.ShowDialog(this);
            }
            finally
            {
                _isDialogOpen = false;
            }
        }

        private async void OpenProjectEditorDialog()
        {
            if (_isDialogOpen || DataContext is not MainWindowViewModel vm) return;

            _isDialogOpen = true;
            try
            {
                var projectWindow = new ProjectEditorWindow { DataContext = vm };
                await projectWindow.ShowDialog(this);
            }
            finally
            {
                _isDialogOpen = false;
            }
        }

        // --- FOLDER PICKER FOR INLINE SYNC PROFILE EDITOR ---
        private async void BrowsePeerFolders_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Folder(s) or Drive(s) to Add to Sync Profile",
                AllowMultiple = true
            });

            if (results != null)
            {
                foreach (var folder in results)
                {
                    string? local = folder.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(local))
                    {
                        vm.AddPeerFolderToEditor(local);
                    }
                }
            }
        }

        // --- DAILY PDF & CSV REPORT SAVE PICKERS ---
        private async void ExportDailyPdf_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Daily DIT PDF Report",
                SuggestedFileName = vm.BuildDefaultReportBaseName() + ".pdf",
                DefaultExtension = "pdf",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("PDF Document") { Patterns = new[] { "*.pdf" } }
                }
            });

            string? path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                await vm.ExportDailyPdfToPathAsync(path);
            }
        }

        private async void ExportDailyCsv_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Transfer Ledger CSV",
                SuggestedFileName = vm.BuildDefaultReportBaseName() + ".csv",
                DefaultExtension = "csv",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("CSV Spreadsheet") { Patterns = new[] { "*.csv" } }
                }
            });

            string? path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                await vm.ExportCsvToPathAsync(path);
            }
        }

        // --- FLOATING DRAG GHOST POSITIONING (60 FPS OS CURSOR TRACKING + DRAGOVER FALLBACK) ---
        private void StartGhostTracking()
        {
            _ghostTrackTimer?.Stop();
            _ghostTrackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _ghostTrackTimer.Tick += (_, _) => UpdateGhostFromCursor();
            _ghostTrackTimer.Start();
            UpdateGhostFromCursor();
        }

        private void StopGhostTracking()
        {
            _ghostTrackTimer?.Stop();
            _ghostTrackTimer = null;
            if (VolumeDragGhost != null)
            {
                VolumeDragGhost.IsVisible = false;
            }
        }

        private void UpdateGhostFromCursor()
        {
            if (!_isDraggingVolume || VolumeDragGhost == null || DragGhostLayer == null)
                return;

            if (OperatingSystem.IsWindows() && GetCursorPos(out Win32Point screenPt))
            {
                Point clientPos = this.PointToClient(new PixelPoint(screenPt.X, screenPt.Y));
                Canvas.SetLeft(VolumeDragGhost, clientPos.X + 14);
                Canvas.SetTop(VolumeDragGhost, clientPos.Y - 22);
            }
        }

        private void RootWindow_DragOver(object? sender, DragEventArgs e)
        {
            if (!_isDraggingVolume || VolumeDragGhost == null || DragGhostLayer == null)
                return;

            Point pos = e.GetPosition(DragGhostLayer);
            Canvas.SetLeft(VolumeDragGhost, pos.X + 14);
            Canvas.SetTop(VolumeDragGhost, pos.Y - 22);
        }

        // --- HARDWARE BAY VOLUME DRAG & SORT HANDLERS ---
        private void VolumeCard_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.Source is Visual v && (v.FindAncestorOfType<Button>() != null || v.FindAncestorOfType<TextBox>() != null))
            {
                _pressedVolume = null;
                _lastPressArgs = null;
                return;
            }

            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
                sender is Control { DataContext: VolumeEntity vol })
            {
                _pressedVolume = vol;
                _lastPressArgs = e;
                _pressOrigin = e.GetPosition(this);
            }
        }

        private async void VolumeCard_PointerMoved(object? sender, PointerEventArgs e)
        {
            if (_pressedVolume == null || _lastPressArgs == null || _isDraggingVolume) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _pressedVolume = null;
                _lastPressArgs = null;
                return;
            }

            Point pos = e.GetPosition(this);
            if (Math.Abs(pos.X - _pressOrigin.X) < 6 && Math.Abs(pos.Y - _pressOrigin.Y) < 6)
                return;

            var vol = _pressedVolume;
            var triggerArgs = _lastPressArgs;
            _pressedVolume = null;
            _lastPressArgs = null;
            _isDraggingVolume = true;

            // Populate & reveal floating ghost card + start 60fps cursor tracking
            if (VolumeDragGhost != null && DragGhostLayer != null)
            {
                GhostDriveLetter.Text = vol.LastKnownLetter;
                GhostDriveName.Text = vol.DisplayName;
                GhostDriveStorage.Text = vol.StorageText;
                VolumeDragGhost.BorderBrush = vol.HasTapeColor ? Brush.Parse(vol.TapeColorHex) : GetThemeBrush("GoldBrush", "#E3C98F");
                VolumeDragGhost.IsVisible = true;
                StartGhostTracking();
            }

            try
            {
                var dt = new DataTransfer();
                dt.Add(DataTransferItem.CreateText($"{VolumeDragPrefix}{vol.HybridKey}|{vol.LastKnownLetter}"));

                await DragDrop.DoDragDropAsync(triggerArgs, dt, DragDropEffects.Copy | DragDropEffects.Move);
            }
            finally
            {
                _isDraggingVolume = false;
                StopGhostTracking();
            }
        }

        private void VolumeCard_PointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _pressedVolume = null;
            _lastPressArgs = null;
        }

        private void VolumeCard_DragEnter(object? sender, DragEventArgs e)
        {
            if (sender is Border border &&
                e.DataTransfer.TryGetText() is { } text &&
                text.StartsWith(VolumeDragPrefix, StringComparison.Ordinal))
            {
                border.BorderBrush = GetThemeBrush("GoldBrush", "#E3C98F");
                border.BorderThickness = new Thickness(2);
            }
        }

        private void VolumeCard_DragLeave(object? sender, DragEventArgs e)
        {
            if (sender is Border border)
            {
                border.BorderBrush = GetThemeBrush("LnBrush", "#1F2A3B");
                border.BorderThickness = new Thickness(1);
            }
        }

        private void VolumeCard_DragOver(object? sender, DragEventArgs e)
        {
            string? text = e.DataTransfer.TryGetText();
            e.DragEffects = text != null && text.StartsWith(VolumeDragPrefix, StringComparison.Ordinal)
                ? DragDropEffects.Move
                : DragDropEffects.None;
        }

        private void VolumeCard_Drop(object? sender, DragEventArgs e)
        {
            if (sender is Border border)
            {
                border.BorderBrush = GetThemeBrush("LnBrush", "#1F2A3B");
                border.BorderThickness = new Thickness(1);
            }

            if (DataContext is not MainWindowViewModel vm ||
                sender is not Control { DataContext: VolumeEntity targetVolume })
            {
                return;
            }

            string? text = e.DataTransfer.TryGetText();
            if (TryParseVolumeDragPayload(text, out string sourceHybridKey, out _))
            {
                vm.ReorderVolumes(sourceHybridKey, targetVolume.HybridKey);
                e.Handled = true;
            }
        }

        // --- INLINE PROFILE DROPZONE HANDLERS ---
        private void PeerDropZone_DragEnter(object? sender, DragEventArgs e)
        {
            if (PeerFolderDropZone != null)
            {
                PeerFolderDropZone.Background = GetThemeBrush("BbgBrush", "#0D2236");
            }
        }

        private void PeerDropZone_DragLeave(object? sender, DragEventArgs e)
        {
            if (PeerFolderDropZone != null)
            {
                PeerFolderDropZone.Background = GetThemeBrush("Bg2Brush", "#111A28");
            }
        }

        private void PeerDropZone_DragOver(object? sender, DragEventArgs e)
        {
            string? text = e.DataTransfer.TryGetText();
            var files = e.DataTransfer.TryGetFiles();

            if ((text != null && text.StartsWith(VolumeDragPrefix, StringComparison.Ordinal)) ||
                (files != null && files.Any()))
            {
                e.DragEffects = DragDropEffects.Copy;
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
            }
        }

        private void PeerDropZone_Drop(object? sender, DragEventArgs e)
        {
            if (PeerFolderDropZone != null)
            {
                PeerFolderDropZone.Background = GetThemeBrush("Bg2Brush", "#111A28");
            }

            if (DataContext is not MainWindowViewModel vm) return;

            string? text = e.DataTransfer.TryGetText();
            if (TryParseVolumeDragPayload(text, out _, out string driveRoot))
            {
                vm.AddPeerFolderToEditor(driveRoot);
                e.Handled = true;
                return;
            }

            var items = e.DataTransfer.TryGetFiles();
            if (items != null)
            {
                foreach (var item in items)
                {
                    string? localPath = item.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(localPath))
                    {
                        vm.AddPeerFolderToEditor(localPath);
                    }
                }
                e.Handled = true;
            }
        }

        // --- OFFLOAD MEDIA 1 -> N DROP ZONES & FOLDER PICKERS ---
        private async void BrowseOffloadSource_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Source Camera Card or Media Folder",
                AllowMultiple = false
            });

            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.SetOffloadSourcePath(local);
            }
        }

        private async void BrowseOffloadDestinations_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Destination Drive(s) or Folder(s) for Simultaneous Offload",
                AllowMultiple = true
            });

            if (results != null)
            {
                foreach (var folder in results)
                {
                    string? local = folder.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(local))
                    {
                        vm.AddOffloadDestinationRoot(local);
                    }
                }
            }
        }

        private void OffloadSource_DragEnter(object? sender, DragEventArgs e)
        {
            if (OffloadSourceDropZone != null) OffloadSourceDropZone.Background = GetThemeBrush("BbgBrush", "#0D2236");
        }

        private void OffloadSource_DragLeave(object? sender, DragEventArgs e)
        {
            if (OffloadSourceDropZone != null) OffloadSourceDropZone.Background = Brushes.Transparent;
        }

        private void OffloadSource_Drop(object? sender, DragEventArgs e)
        {
            if (OffloadSourceDropZone != null) OffloadSourceDropZone.Background = Brushes.Transparent;
            if (DataContext is not MainWindowViewModel vm) return;

            string? text = e.DataTransfer.TryGetText();
            if (TryParseVolumeDragPayload(text, out _, out string driveRoot))
            {
                vm.SetOffloadSourcePath(driveRoot);
                e.Handled = true;
                return;
            }

            var first = e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(first))
            {
                vm.SetOffloadSourcePath(first);
                e.Handled = true;
            }
        }

        // --- CLOUD DELIVERY DROP ZONE & FOLDER PICKERS ---
        private async void BrowseCloudTargetFolder_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Mounted Cloud Folder (Google Drive, Dropbox, OneDrive, NAS)",
                AllowMultiple = false
            });

            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.EditCloudDestPath = local;
            }
        }

        private async void BrowseCloudUploadFolder_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Folder of Proxies, LUTs, Sound, or Reports to Queue for Cloud Delivery",
                AllowMultiple = true
            });

            if (results != null)
            {
                foreach (var folder in results)
                {
                    string? local = folder.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(local))
                    {
                        await vm.EnqueueDroppedPathForCloudAsync(local);
                    }
                }
            }
        }

        private void CloudDropZone_DragEnter(object? sender, DragEventArgs e)
        {
            if (CloudUploadDropZone != null) CloudUploadDropZone.Background = GetThemeBrush("BbgBrush", "#0D2236");
        }

        private void CloudDropZone_DragLeave(object? sender, DragEventArgs e)
        {
            if (CloudUploadDropZone != null) CloudUploadDropZone.Background = GetThemeBrush("Bg2Brush", "#111A28");
        }

        private async void CloudDropZone_Drop(object? sender, DragEventArgs e)
        {
            if (CloudUploadDropZone != null) CloudUploadDropZone.Background = GetThemeBrush("Bg2Brush", "#111A28");
            if (DataContext is not MainWindowViewModel vm) return;

            string? text = e.DataTransfer.TryGetText();
            if (TryParseVolumeDragPayload(text, out _, out string driveRoot))
            {
                await vm.EnqueueDroppedPathForCloudAsync(driveRoot);
                e.Handled = true;
                return;
            }

            var items = e.DataTransfer.TryGetFiles();
            if (items != null)
            {
                foreach (var item in items)
                {
                    string? local = item.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(local))
                    {
                        await vm.EnqueueDroppedPathForCloudAsync(local);
                    }
                }
                e.Handled = true;
            }
        }

        // --- PROXY GENERATOR BROWSE & DRAG-DROP HANDLERS ---

        private async void BrowseProxySourceFolder_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Source Media Folder for Proxy Watch Folder",
                AllowMultiple = false
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.EditProxySourceFolder = local;
            }
        }

        private async void BrowseProxyOutputRoot_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Dedicated Proxy Output Root (Originals Will Never Be Copied Here)",
                AllowMultiple = false
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.EditProxyCustomOutputRoot = local;
            }
        }

        private async void BrowseQuickProxyOutputRoot_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Dedicated Proxy Destination Folder",
                AllowMultiple = false
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.QuickProxyCustomOutputRoot = local;
            }
        }

        private async void BrowseProxyLut_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select .cube 3D LUT File",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("3D LUT (.cube)") { Patterns = new[] { "*.cube" } },
                    FilePickerFileTypes.All
                }
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.EditProxyLutPath = local;
            }
        }

        private async void BrowseQuickProxyFolder_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Folder of Video Clips to Transcode into Proxies",
                AllowMultiple = true
            });
            if (results != null)
            {
                var paths = results.Select(r => r.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
                if (paths.Count > 0) vm.EnqueueQuickProxyPaths(paths);
            }
        }

        private async void ExtractProxiesForFolder_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (sender is not Button { Tag: ProxyWatchFolder folder }) return;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"Extract Proxies from '{folder.Name}' Into Destination Folder",
                AllowMultiple = false
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                await vm.ExtractProxiesToFolderAsync(folder, local);
            }
        }

        private void ProxyDropZone_DragEnter(object? sender, DragEventArgs e)
        {
            if (ProxyQuickDropZone != null) ProxyQuickDropZone.Background = GetThemeBrush("GbgBrush", "#2A2210");
        }

        private void ProxyDropZone_DragLeave(object? sender, DragEventArgs e)
        {
            if (ProxyQuickDropZone != null) ProxyQuickDropZone.Background = GetThemeBrush("Bg2Brush", "#111A28");
        }

        private void ProxyDropZone_Drop(object? sender, DragEventArgs e)
        {
            if (ProxyQuickDropZone != null) ProxyQuickDropZone.Background = GetThemeBrush("Bg2Brush", "#111A28");
            if (DataContext is not MainWindowViewModel vm) return;

            string? text = e.DataTransfer.TryGetText();
            if (TryParseVolumeDragPayload(text, out _, out string driveRoot))
            {
                vm.EnqueueQuickProxyPaths(new[] { driveRoot });
                e.Handled = true;
                return;
            }

            var items = e.DataTransfer.TryGetFiles();
            if (items != null)
            {
                var paths = items.Select(i => i.TryGetLocalPath()).Where(p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToList();
                if (paths.Count > 0) vm.EnqueueQuickProxyPaths(paths);
                e.Handled = true;
            }
        }

        private async void CopyFeedbackReport_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            if (!vm.TryBuildFeedbackPayload(out string subject, out string body, out _))
                return;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel?.Clipboard != null)
            {
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(
                    topLevel.Clipboard,
                    $"{subject}{Environment.NewLine}{Environment.NewLine}{body}");
                vm.NotifyFeedbackCopiedToClipboard();
            }
        }

        private async void BrowseOffloadAutoProxyLocation_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Custom Proxy Output Folder for Post-Offload Proxies",
                AllowMultiple = false
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.OffloadAutoProxyCustomLocationRoot = local;
            }
        }

        private async void BrowseOffloadAutoProxyLut_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select .cube 3D LUT for Post-Offload Proxies",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("3D LUT (.cube)") { Patterns = new[] { "*.cube" } },
                    FilePickerFileTypes.All
                }
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.OffloadAutoProxyLutPath = local;
            }
        }

        private async void BrowseSyncAutoProxyLocation_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Custom Proxy Output Folder for Sync Profile",
                AllowMultiple = false
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.EditSyncAutoProxyCustomLocationRoot = local;
            }
        }

        private async void BrowseSyncAutoProxyLut_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var results = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select .cube 3D LUT for Sync Profile Proxies",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("3D LUT (.cube)") { Patterns = new[] { "*.cube" } },
                    FilePickerFileTypes.All
                }
            });
            string? local = results?.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
            {
                vm.EditSyncAutoProxyLutPath = local;
            }
        }

        // --- EXPANDABLE HARDWARE BAY SUBFOLDER DRAG-AND-DROP & CONTEXT MENU ---

        private VolumeFolderNode? _pressedFolderNode;
        private PointerPressedEventArgs? _lastFolderPressArgs;
        private Point _folderPressOrigin;
        private bool _isDraggingFolderNode;

        private void FolderNode_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
                sender is Border { DataContext: VolumeFolderNode node })
            {
                _pressedFolderNode = node;
                _lastFolderPressArgs = e;
                _folderPressOrigin = e.GetPosition(this);
                e.Handled = true;
            }
        }

        private async void FolderNode_PointerMoved(object? sender, PointerEventArgs e)
        {
            if (_pressedFolderNode == null || _lastFolderPressArgs == null || _isDraggingFolderNode) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _pressedFolderNode = null;
                _lastFolderPressArgs = null;
                return;
            }

            Point pos = e.GetPosition(this);
            if (Math.Abs(pos.X - _folderPressOrigin.X) < 6 && Math.Abs(pos.Y - _folderPressOrigin.Y) < 6)
                return;

            var node = _pressedFolderNode;
            var triggerArgs = _lastFolderPressArgs;
            _pressedFolderNode = null;
            _lastFolderPressArgs = null;
            _isDraggingFolderNode = true;

            if (VolumeDragGhost != null && DragGhostLayer != null)
            {
                GhostDriveLetter.Text = "DIR";
                GhostDriveName.Text = node.Name;
                GhostDriveStorage.Text = node.FullPath;
                VolumeDragGhost.BorderBrush = GetThemeBrush("BlueBrush", "#7CC0FF");
                VolumeDragGhost.IsVisible = true;
                StartGhostTracking();
            }

            try
            {
                var dt = new DataTransfer();
                dt.Add(DataTransferItem.CreateText($"{VolumeDragPrefix}FOLDER|{node.FullPath}"));
                await DragDrop.DoDragDropAsync(triggerArgs, dt, DragDropEffects.Copy | DragDropEffects.Move);
            }
            finally
            {
                _isDraggingFolderNode = false;
                StopGhostTracking();
            }
        }

        private void FolderNode_PointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            var clickedNode = _pressedFolderNode;
            bool wasDrag = _isDraggingFolderNode;
            _pressedFolderNode = null;
            _lastFolderPressArgs = null;

            if (clickedNode != null && !wasDrag && DataContext is MainWindowViewModel vm)
            {
                vm.ToggleFolderNodeExpandCommand.Execute(clickedNode);
            }
        }

        private void FolderNode_OpenExplorer_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeFolderNode node })
            {
                vm.OpenFolderInExplorerCommand.Execute(node.FullPath);
            }
        }

        private void FolderNode_UseAsOffloadSource_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeFolderNode node })
            {
                vm.SetOffloadSourcePath(node.FullPath);
                vm.NavigateToCommand.Execute("Offload");
            }
        }

        private void FolderNode_QueueProxy_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeFolderNode node })
            {
                vm.EnqueueQuickProxyPaths(new[] { node.FullPath });
                vm.NavigateToCommand.Execute("Proxy");
            }
        }

        private void FolderNode_VerifyMhl_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeFolderNode node })
            {
                vm.OpenMhlVerifierModalCommand.Execute(node.FullPath);
            }
        }

        private async void BrowseMhlVerifyFolder_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Backup Drive or Folder Containing ascmhl\\",
                AllowMultiple = false
            });

            if (folders != null && folders.Count > 0)
            {
                string? local = folders[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(local))
                    vm.MhlVerifyFolderPath = local;
            }
        }

        private async void FolderNode_CopyPath_Click(object? sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { DataContext: VolumeFolderNode node })
            {
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel?.Clipboard != null)
                {
                    await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(topLevel.Clipboard, node.FullPath);
                }
            }
        }

        private static bool TryParseVolumeDragPayload(string? text, out string hybridKey, out string driveLetter)
        {
            hybridKey = string.Empty;
            driveLetter = string.Empty;
            if (string.IsNullOrWhiteSpace(text) || !text.StartsWith(VolumeDragPrefix, StringComparison.Ordinal))
                return false;

            string[] parts = text.Split('|');
            if (parts.Length < 3) return false;

            hybridKey = parts[1];
            driveLetter = parts[2];
            return !string.IsNullOrWhiteSpace(driveLetter);
        }

        // --- GAFF TAPE SWATCHES & RIGHT-CLICK CONTEXT MENU HANDLERS ---
        private void TapeSwatch_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is Button { DataContext: VolumeEntity vol, Tag: string hex })
            {
                vm.SetVolumeTapeColor(vol, hex);
            }
        }

        private void VolumeContext_SetTape_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeEntity vol, Tag: string hex })
            {
                vm.SetVolumeTapeColor(vol, hex);
            }
        }

        private void VolumeContext_SetRole_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeEntity vol, Tag: string role })
            {
                vm.SetVolumeRoleTag(vol, role);
            }
        }

        private void VolumeContext_OpenExplorer_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeEntity vol })
            {
                vm.OpenFolderInExplorerCommand.Execute(vol.LastKnownLetter);
            }
        }

        private void VolumeContext_FakeFormat_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeEntity vol })
            {
                vm.RequestManualFakeFormatCommand.Execute(vol);
            }
        }

        private void VolumeContext_RestoreFakeFormat_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm &&
                sender is MenuItem { DataContext: VolumeEntity vol })
            {
                vm.RestoreFakeFormattedCardCommand.Execute(vol);
            }
        }

        private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
        {
            if (AllowExplicitClose) return;

            if (DataContext is MainWindowViewModel vm)
            {
                if (vm.ShouldMinimizeToTrayOnClose())
                {
                    e.Cancel = true;
                    Hide();
                    string trayMsg = vm.HasAnyRunningOrQueuedWork
                        ? "Active transfer continues safely in the background. Click the tray icon anytime to monitor progress."
                        : "Filmrausch DIT Suite is running in the background. Active Watchdog syncs continue automatically.";
                    NotifyMinimizedToTray(trayMsg);
                    return;
                }

                // Minimize-to-Tray is disabled -> closing would terminate the app!
                // NEVER allow silent shutdown while a transfer, offload, sync, or cloud upload is running!
                if (vm.HasAnyRunningOrQueuedWork)
                {
                    e.Cancel = true;
                    vm.PromptExitDuringTransfer();
                    return;
                }
            }

            // Route full exit through App.BeginGracefulShutdownAsync so the animated closing popup appears!
            if (Avalonia.Application.Current is App app &&
                Avalonia.Application.Current.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                e.Cancel = true;
                _ = app.BeginGracefulShutdownAsync(desktop);
            }
        }

        public MainWindowViewModel? DetachViewModelForAsyncShutdown()
        {
            var vm = _subscribedVm;
            if (vm != null)
            {
                vm.RequestOpenSettings -= OpenSettingsDialog;
                vm.RequestOpenProjectEditor -= OpenProjectEditorDialog;
                _subscribedVm = null;
            }
            return vm;
        }

        public void NotifyMinimizedToTray(string message)
        {
            try
            {
                var handle = TryGetPlatformHandle();
                if (handle != null && handle.Handle != IntPtr.Zero)
                {
                    FilmrauschDITSuite.Hardware.WindowsStartupManager.ShowBackgroundNotification(
                        handle.Handle,
                        "Filmrausch DIT Suite — Background Mode",
                        message);
                }
            }
            catch { }
        }

        private void OnMainWindowClosed(object? sender, EventArgs e)
        {
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenSettings -= OpenSettingsDialog;
                _subscribedVm.RequestOpenProjectEditor -= OpenProjectEditorDialog;
                _subscribedVm.Dispose();
            }
        }
    }
}
