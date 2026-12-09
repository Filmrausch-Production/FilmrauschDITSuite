using Avalonia.Controls;
using Avalonia.Interactivity;
using FilmrauschDITSuite.UI.ViewModels;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class SettingsWindow : Window
    {
        public SettingsWindow()
        {
            InitializeComponent();
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Save_Click(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.SaveAppSettingsCommand.Execute(null);
            }
            Close();
        }
    }
}
