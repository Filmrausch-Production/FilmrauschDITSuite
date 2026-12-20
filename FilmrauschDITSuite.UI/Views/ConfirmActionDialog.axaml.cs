using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using FilmrauschDITSuite.UI.Services;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class ConfirmActionDialog : Window
    {
        private readonly string? _requiredTypedText;

        public ConfirmActionDialog() : this("Confirm action", "Are you sure?", "Delete", null) { }

        public ConfirmActionDialog(string title, string message, string confirmLabel = "Delete", string? requireTypedText = null)
        {
            _requiredTypedText = string.IsNullOrWhiteSpace(requireTypedText) ? null : requireTypedText.Trim();
            InitializeComponent();
            AppThemeService.Instance.RegisterWindow(this);

            Title = title;
            TitleText.Text = title;
            MessageText.Text = message;
            ConfirmButton.Content = confirmLabel;

            if (_requiredTypedText != null)
            {
                TypedConfirmPanel.IsVisible = true;
                TypedConfirmPrompt.Text = $"Type \"{_requiredTypedText}\" to confirm:";
                ConfirmButton.IsEnabled = false;
                TypedConfirmBox.TextChanged += (_, _) =>
                {
                    ConfirmButton.IsEnabled = string.Equals(
                        TypedConfirmBox.Text?.Trim(),
                        _requiredTypedText,
                        StringComparison.OrdinalIgnoreCase);
                };
            }

            // Focus Cancel by default so an accidental Enter never deletes anything!
            Opened += (_, _) => CancelButton.Focus();
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
        private void Confirm_Click(object? sender, RoutedEventArgs e) => Close(true);

        public static async Task<bool> ShowAsync(
            string title,
            string message,
            string confirmLabel = "Delete",
            string? requireTypedText = null,
            Window? explicitOwner = null)
        {
            Window? owner = explicitOwner;
            if (owner == null && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                owner = desktop.Windows.LastOrDefault(w => w.IsActive && w.IsVisible)
                        ?? desktop.Windows.LastOrDefault(w => w.IsVisible)
                        ?? desktop.MainWindow;
            }

            var dlg = new ConfirmActionDialog(title, message, confirmLabel, requireTypedText);
            if (owner != null)
            {
                return await dlg.ShowDialog<bool>(owner);
            }

            var tcs = new TaskCompletionSource<bool>();
            dlg.Closed += (_, _) => tcs.TrySetResult(false);
            dlg.Show();
            return await tcs.Task;
        }
    }
}
