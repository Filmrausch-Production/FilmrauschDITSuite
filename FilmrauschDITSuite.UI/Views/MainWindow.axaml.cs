using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.UI.ViewModels;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class MainWindow : Window
    {
        private const string VolumeDragPrefix = "FILMRAUSCH_VOLUME|";

        private MainWindowViewModel? _subscribedVm;
        private bool _isDialogOpen;

        // Drag initiation state for Hardware Bay volume cards
        private VolumeEntity? _pressedVolume;
        private PointerPressedEventArgs? _lastPressArgs;
        private Point _pressOrigin;
        private bool _isDraggingVolume;

        public MainWindow()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
            Closed += OnMainWindowClosed;
        }

        private void OnDataContextChanged(object? sender, EventArgs e)
        {
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenSettings -= OpenSettingsDialog;
            }

            _subscribedVm = DataContext as MainWindowViewModel;
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenSettings += OpenSettingsDialog;
            }
        }

        private async void OpenSettingsDialog()
        {
            if (_isDialogOpen || DataContext is not MainWindowViewModel vm)
                return;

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

        // --- HARDWARE BAY VOLUME DRAG & SORT HANDLERS ---
        private void VolumeCard_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            // Ignore clicks directly on interactive Buttons or TextBoxes inside the card
            if (e.Source is Visual v && (v.FindAncestorOfType<Button>() != null || v.FindAncestorOfType<TextBox>() != null))
            {
                _pressedVolume = null;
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

            try
            {
                var dt = new DataTransfer();
                dt.Add(DataTransferItem.CreateText($"{VolumeDragPrefix}{vol.HybridKey}|{vol.LastKnownLetter}"));

                await DragDrop.DoDragDropAsync(triggerArgs, dt, DragDropEffects.Copy | DragDropEffects.Move);
            }
            finally
            {
                _isDraggingVolume = false;
            }
        }

        private void VolumeCard_PointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _pressedVolume = null;
            _lastPressArgs = null;
        }

        private void VolumeCard_DragOver(object? sender, DragEventArgs e)
        {
            string? text = e.DataTransfer.TryGetText();
            if (text != null && text.StartsWith(VolumeDragPrefix, StringComparison.Ordinal))
            {
                e.DragEffects = DragDropEffects.Move;
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
            }
        }

        private void VolumeCard_Drop(object? sender, DragEventArgs e)
        {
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

        // --- INLINE PROFILE DROPZONE HANDLERS (ACCEPTS EXPLORER FOLDERS + HARDWARE BAY VOLUMES) ---
        private void PeerDropZone_DragEnter(object? sender, DragEventArgs e)
        {
            if (PeerFolderDropZone != null)
            {
                PeerFolderDropZone.Background = Brush.Parse("#122130");
            }
        }

        private void PeerDropZone_DragLeave(object? sender, DragEventArgs e)
        {
            if (PeerFolderDropZone != null)
            {
                PeerFolderDropZone.Background = Brush.Parse("#0A1118");
            }
        }

        private void PeerDropZone_DragOver(object? sender, DragEventArgs e)
        {
            string? text = e.DataTransfer.TryGetText();
            var files = e.DataTransfer.TryGetFiles();

            if ((text != null && text.StartsWith(VolumeDragPrefix, StringComparison.Ordinal)) ||
                (files != null && System.Linq.Enumerable.Any(files)))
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
                PeerFolderDropZone.Background = Brush.Parse("#0A1118");
            }

            if (DataContext is not MainWindowViewModel vm) return;

            // 1. Check if user dragged a Volume Card from the Hardware Bay sidebar
            string? text = e.DataTransfer.TryGetText();
            if (TryParseVolumeDragPayload(text, out _, out string driveRoot))
            {
                vm.AddPeerFolderToEditor(driveRoot);
                e.Handled = true;
                return;
            }

            // 2. Check if user dragged folder(s) / drive(s) from Windows Explorer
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

        private void OnMainWindowClosed(object? sender, EventArgs e)
        {
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenSettings -= OpenSettingsDialog;
                _subscribedVm.Dispose();
            }
        }
    }
}
