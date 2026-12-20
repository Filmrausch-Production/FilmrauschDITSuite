using Avalonia.Controls;
using Avalonia.Interactivity;
using FilmrauschDITSuite.Core.Theming;
using FilmrauschDITSuite.UI.Services;
using FilmrauschDITSuite.UI.ViewModels;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class SettingsWindow : Window
    {
        private readonly ThemeSettings _initialThemeSnapshot;
        private bool _saved;

        public SettingsWindow()
        {
            _initialThemeSnapshot = AppThemeService.Instance.CurrentSettings.Clone();
            InitializeComponent();
            AppThemeService.Instance.RegisterWindow(this);
            Closed += (_, _) =>
            {
                if (!_saved)
                {
                    AppThemeService.Instance.ApplySettings(_initialThemeSnapshot);
                    if (DataContext is MainWindowViewModel vm)
                    {
                        vm.LoadAppearanceSettingsIntoEditor(_initialThemeSnapshot);
                    }
                }
            };
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Save_Click(object? sender, RoutedEventArgs e)
        {
            _saved = true;
            if (DataContext is MainWindowViewModel vm)
            {
                vm.SaveAppSettingsCommand.Execute(null);
            }
            Close();
        }
    }
}
