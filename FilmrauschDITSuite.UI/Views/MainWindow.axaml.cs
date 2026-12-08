using Avalonia.Controls;
using Avalonia.Interactivity;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
        }

        private async void OpenNewProfile_Click(object? sender, RoutedEventArgs e)
        {
            var builderWindow = new ProfileBuilderWindow
            {
                DataContext = this.DataContext // Pass the ViewModel to the popup!
            };

            await builderWindow.ShowDialog(this);
        }
    }
}