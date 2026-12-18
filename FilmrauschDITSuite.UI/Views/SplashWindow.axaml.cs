using Avalonia.Controls;
using Avalonia.Threading;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class SplashWindow : Window
    {
        public SplashWindow()
        {
            InitializeComponent();
            try
            {
                var updater = new FilmrauschDITSuite.UI.Services.UpdateService();
                VersionSubtitleText.Text = $"DIT SUITE  {updater.CurrentVersionDisplay}";
            }
            catch
            {
                VersionSubtitleText.Text = "DIT SUITE";
            }
        }

        public SplashWindow(string headline, string subtitle) : this()
        {
            HeadlineText.Text = headline;
            SubtitleText.Text = subtitle;
        }

        public void UpdateStatus(string headline, string subtitle)
        {
            Dispatcher.UIThread.Post(() =>
            {
                HeadlineText.Text = headline;
                SubtitleText.Text = subtitle;
            });
        }
    }
}
