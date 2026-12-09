using System;
using Avalonia.Controls;
using FilmrauschDITSuite.UI.ViewModels;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class MainWindow : Window
    {
        private MainWindowViewModel? _subscribedVm;
        private bool _isDialogOpen;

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
                _subscribedVm.RequestOpenProfileBuilder -= OpenProfileBuilderDialog;
                _subscribedVm.RequestOpenSettings -= OpenSettingsDialog;
            }

            _subscribedVm = DataContext as MainWindowViewModel;
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenProfileBuilder += OpenProfileBuilderDialog;
                _subscribedVm.RequestOpenSettings += OpenSettingsDialog;
            }
        }

        private async void OpenProfileBuilderDialog()
        {
            if (_isDialogOpen || DataContext is not MainWindowViewModel vm)
                return;

            _isDialogOpen = true;
            try
            {
                var builderWindow = new ProfileBuilderWindow { DataContext = vm };
                await builderWindow.ShowDialog(this);
            }
            finally
            {
                _isDialogOpen = false;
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

        private void OnMainWindowClosed(object? sender, EventArgs e)
        {
            if (_subscribedVm != null)
            {
                _subscribedVm.RequestOpenProfileBuilder -= OpenProfileBuilderDialog;
                _subscribedVm.RequestOpenSettings -= OpenSettingsDialog;
                _subscribedVm.Dispose();
            }
        }
    }
}
