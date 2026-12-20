using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FilmrauschDITSuite.UI.Services;
using FilmrauschDITSuite.UI.ViewModels;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class ProjectEditorWindow : Window
    {
        public ProjectEditorWindow()
        {
            InitializeComponent();
            AppThemeService.Instance.RegisterWindow(this);
        }

        private async void BrowseLogo_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Production / Company Logo",
                AllowMultiple = false,
                FileTypeFilter = new List<FilePickerFileType>
                {
                    new("Images") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp" } }
                }
            });

            if (files != null && files.Count > 0)
            {
                string? local = files[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(local))
                {
                    vm.EditProjectLogoPath = local;
                }
            }
        }

        private void ClearLogo_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.EditProjectLogoPath = string.Empty;
            }
        }

        private async void BrowseProjectOffloadDest_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Project Offload Backup Drive(s) or Folder(s)",
                AllowMultiple = true
            });

            if (folders != null)
            {
                foreach (var f in folders)
                {
                    string? local = f.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(local))
                        vm.AddProjectOffloadDestination(local);
                }
            }
        }

        private void RemoveProjectOffloadDest_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm && sender is Button { Tag: string path })
            {
                vm.RemoveProjectOffloadDestinationCommand.Execute(path);
            }
        }

        private async void BrowseOffloadAutoProxyLocation_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Additional / Custom Proxy Output Folder(s)",
                AllowMultiple = true
            });

            if (folders != null)
            {
                foreach (var f in folders)
                {
                    string? local = f.TryGetLocalPath();
                    if (!string.IsNullOrWhiteSpace(local))
                        vm.AddOffloadAutoProxyLocation(local);
                }
            }
        }

        private async void BrowseOffloadAutoProxyLut_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainWindowViewModel vm) return;
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select 3D LUT (.cube)",
                AllowMultiple = false,
                FileTypeFilter = new List<FilePickerFileType>
                {
                    new("3D LUT") { Patterns = new[] { "*.cube" } }
                }
            });

            if (files != null && files.Count > 0)
            {
                string? local = files[0].TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(local))
                    vm.OffloadAutoProxyLutPath = local;
            }
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

        private void Save_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm && vm.TrySaveProjectEditor())
            {
                Close();
            }
        }

        private void Delete_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm && vm.TryDeleteEditingProject())
            {
                Close();
            }
        }

        private void Duplicate_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm && vm.DuplicateEditingProject() != null)
            {
                Close();
            }
        }
    }
}
