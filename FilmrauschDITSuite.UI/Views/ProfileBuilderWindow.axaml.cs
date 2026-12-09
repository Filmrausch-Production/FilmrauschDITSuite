using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FilmrauschDITSuite.UI.ViewModels;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class ProfileBuilderWindow : Window
    {
        public ProfileBuilderWindow()
        {
            InitializeComponent();
            Closed += OnWindowClosed;
        }

        private async Task<string?> PickFolderAsync(string title)
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return null;

            var result = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false
            });

            return (result != null && result.Count > 0) ? result[0].Path.LocalPath : null;
        }

        private async void BrowseSourceFolder_Click(object? sender, RoutedEventArgs e)
        {
            var folderPath = await PickFolderAsync("Select the Source Camera Card / Folder");
            if (!string.IsNullOrEmpty(folderPath) && DataContext is MainWindowViewModel vm)
            {
                vm.SourceFolderPath = folderPath;
            }
        }

        private async void AddDestinationFolder_Click(object? sender, RoutedEventArgs e)
        {
            var folderPath = await PickFolderAsync("Select a Destination Backup Target");
            if (!string.IsNullOrEmpty(folderPath) && DataContext is MainWindowViewModel vm)
            {
                if (!vm.DestinationPaths.Contains(folderPath))
                {
                    vm.DestinationPaths.Add(folderPath);
                }
            }
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Save_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                if (vm.TrySaveSyncProfile())
                {
                    Close();
                }
            }
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ResetProfileBuilderForm();
            }
        }
    }
}
