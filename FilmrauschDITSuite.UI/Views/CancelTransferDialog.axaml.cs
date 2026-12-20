using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.UI.Services;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class CancelTransferDialog : Window
    {
        private Button? _continueButton;

        public CancelTransferDialog() : this(new CancelDialogPlan("Cancel transfer", "", System.Array.Empty<CancelOptionItem>())) { }

        public CancelTransferDialog(CancelDialogPlan plan)
        {
            InitializeComponent();
            AppThemeService.Instance.RegisterWindow(this);

            Title = plan.Title;
            TitleText.Text = plan.Title;
            StatusLineText.Text = plan.StatusLine;

            var tx2 = this.TryFindResource("Tx2Brush", ActualThemeVariant, out var r) && r is IBrush b
                ? b
                : Brush.Parse("#97A3B8");

            foreach (var opt in plan.Options)
            {
                var wrapper = new StackPanel { Spacing = 3 };
                var btn = new Button
                {
                    Content = opt.IsRecommended ? $"{opt.Label} (Recommended)" : opt.Label,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                    Padding = new Thickness(14, 10)
                };

                if (opt.Kind == CancelChoiceKind.Continue)
                {
                    btn.Classes.Add("btn-secondary");
                    btn.IsCancel = true;
                    _continueButton = btn;
                }
                else if (opt.IsDanger)
                {
                    btn.Classes.Add("btn-danger");
                }
                else if (opt.IsRecommended)
                {
                    btn.Classes.Add("btn-primary");
                }
                else
                {
                    btn.Classes.Add("btn-secondary");
                }

                var captured = opt.Kind;
                btn.Click += (_, _) => Close(captured);

                wrapper.Children.Add(btn);
                wrapper.Children.Add(new TextBlock
                {
                    Text = opt.Consequence,
                    FontSize = 11.5,
                    Foreground = tx2,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 0, 4, 2)
                });

                OptionsPanel.Children.Add(wrapper);
            }

            // Default focused button is always the safest option (Continue)
            Opened += (_, _) => _continueButton?.Focus();
        }

        public static async Task<CancelChoiceKind> ShowAsync(CancelDialogPlan plan)
        {
            Window? owner = null;
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                owner = desktop.Windows.LastOrDefault(w => w.IsActive && w.IsVisible)
                        ?? desktop.MainWindow;
            }

            var dlg = new CancelTransferDialog(plan);
            if (owner != null)
            {
                return await dlg.ShowDialog<CancelChoiceKind>(owner);
            }

            var tcs = new TaskCompletionSource<CancelChoiceKind>();
            dlg.Closed += (_, _) => tcs.TrySetResult(CancelChoiceKind.Continue);
            dlg.Show();
            return await tcs.Task;
        }
    }
}
