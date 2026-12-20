using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.UI.Services;

namespace FilmrauschDITSuite.UI.Views
{
    public partial class TransferConfigDialog : Window
    {
        private readonly SyncJob? _job;
        private readonly string _plainTextSummary;
        private readonly string? _primaryDestinationPath;

        public TransferConfigDialog() : this(null, "1.2.0") { }

        public TransferConfigDialog(SyncJob? job, string appVersion)
        {
            _job = job;
            _plainTextSummary = job?.ConfigInspectorText ?? string.Empty;
            InitializeComponent();
            AppThemeService.Instance.RegisterWindow(this);

            if (job == null) return;

            DialogTitleText.Text = $"Transfer config · {job.Name}";
            Title = DialogTitleText.Text;

            StatusChipText.Text = job.LivePhaseBadge;
            SummaryTypeText.Text = job.OriginTypeBadge == "OFFLOAD" ? "Offload" : "Sync";
            SummaryProjectText.Text = string.IsNullOrWhiteSpace(job.ProjectName)
                ? "Global"
                : (string.IsNullOrWhiteSpace(job.ShootDay) ? job.ProjectName : $"{job.ProjectName} · {job.ShootDay}");
            SummaryStartedText.Text = job.StartedTimeLabel;
            SummaryResultText.Text = string.IsNullOrWhiteSpace(job.LiveDetailLine) ? job.Status.ToString() : job.LiveDetailLine;

            if (job.OffloadRequest is { } o)
            {
                _primaryDestinationPath = o.DestinationRoots.FirstOrDefault(Directory.Exists) ?? o.DestinationRoots.FirstOrDefault();

                AddKeyValueSection("Source", new[]
                {
                    ("Path", o.SourcePath, true),
                    ("Card serial", string.IsNullOrWhiteSpace(o.SourceHardwareSerial) ? "(unregistered)" : o.SourceHardwareSerial, true),
                    ("Camera & roll", $"{o.CameraLabel} · Roll {o.RollLabel}", false)
                });

                var destRows = o.DestinationRoots.Select((d, idx) => ($"Target {idx + 1}", d, true)).ToList();
                if (destRows.Count == 0) destRows.Add(("Targets", "None configured", false));
                AddKeyValueSection("Destinations", destRows);

                AddKeyValueSection("Selection", new[]
                {
                    ("Scope", o.SelectedRelativePaths.Count > 0 ? $"{o.SelectedRelativePaths.Count} selected clip(s)" : "Full card", false)
                });

                AddKeyValueSection("Verification & safety", new[]
                {
                    ("Algorithm", o.VerificationMode, false),
                    ("Timing", o.VerificationTiming == OffloadVerificationTiming.AtEndOfTransfer ? "At end of transfer" : "After each clip", false),
                    ("Skip existing", o.SkipExistingVerified ? "Yes (verified match)" : "No", false),
                    ("Collision rule", o.CollisionPolicy.ToString(), false),
                    ("Hash retries", o.HashRetries.ToString(), false),
                    ("Hidden files", o.IgnoreHiddenFiles ? "Ignored" : "Included", false),
                    ("Post-offload", $"Fake-Format: {(o.FakeFormatBeforeEject ? "On" : "Off")}  ·  Auto-Eject: {(o.AutoEjectSource ? "On" : "Off")}", false)
                });

                AddKeyValueSection("Folder template", new[]
                {
                    ("Template", o.FolderTokenTemplate, true)
                });

                var activeRules = o.RenameRules?.Where(r => r.IsEnabled && !string.IsNullOrWhiteSpace(r.Pattern)).ToList()
                                  ?? new List<RegexRenameRule>();
                if (activeRules.Count > 0)
                {
                    var ruleRows = activeRules.Select((r, i) =>
                        ($"Rule {i + 1} ({r.AppliesToLabel})", $"Find: {r.Pattern}\nReplace: {r.Replacement}", true)).ToList();
                    AddKeyValueSection("Rename rules", ruleRows);
                }
                else
                {
                    AddKeyValueSection("Rename rules", new[] { ("Rules", "None (keep original names)", false) });
                }

                AddKeyValueSection("Operator & app", new[]
                {
                    ("Operator", string.IsNullOrWhiteSpace(o.OperatorName) ? "(not set)" : o.OperatorName, false),
                    ("App version", appVersion, true)
                });
            }
            else if (job.MultiPeerProfile is { } mp)
            {
                _primaryDestinationPath = mp.PeerFolders.FirstOrDefault(Directory.Exists) ?? mp.PeerFolders.FirstOrDefault();

                var peerRows = mp.PeerFolders.Select((p, i) => ($"Peer {i + 1}", p, true)).ToList();
                AddKeyValueSection("Synced peer folders", peerRows);

                AddKeyValueSection("Verification & options", new[]
                {
                    ("Profile", $"{mp.Name} ({(mp.IsGlobal ? "Global" : "Project")})", false),
                    ("Algorithm", mp.VerificationMode, false),
                    ("Hash retries", mp.HashRetries.ToString(), false),
                    ("Content filter", mp.ContentFilterSummary, false),
                    ("Excludes", string.IsNullOrWhiteSpace(mp.Ignore) ? "(default)" : mp.Ignore, true),
                    ("Auto-Proxy / Cloud", $"Auto-Proxy: {(mp.AutoGenerateProxies ? "On" : "Off")}  ·  Auto-Cloud: {(mp.HasAutoCloudBadge ? "On" : "Off")}", false),
                    ("App version", appVersion, true)
                });
            }
            else
            {
                _primaryDestinationPath = Directory.Exists(job.SideB) ? job.SideB : null;
                AddKeyValueSection("Transfer endpoints", new[]
                {
                    ("Source (Side A)", job.SideA, true),
                    ("Destination (Side B)", job.SideB, true),
                    ("Algorithm", job.VerificationMode, false),
                    ("Filter", job.ProxyMode, false),
                    ("App version", appVersion, true)
                });
            }

            OpenDestBtn.IsVisible = !string.IsNullOrWhiteSpace(_primaryDestinationPath);
        }

        private void AddKeyValueSection(string heading, IEnumerable<(string Key, string Value, bool Mono)> rows)
        {
            var card = new Border { Classes = { "card" }, Padding = new Thickness(16, 14) };
            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(new TextBlock
            {
                Text = heading,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 0, 0, 2)
            });

            var tx2 = TryFindBrush("Tx2Brush", "#97A3B8");
            var tx = TryFindBrush("TxBrush", "#E8EDF5");
            var monoFont = this.TryFindResource("MonoFontFamily", ActualThemeVariant, out var f) && f is FontFamily ff
                ? ff
                : new FontFamily("Cascadia Mono, Consolas, monospace");

            foreach (var (key, val, mono) in rows)
            {
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("150, *") };
                var lbl = new TextBlock
                {
                    Text = key,
                    FontSize = 12,
                    Foreground = tx2,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 12, 0)
                };
                var vText = new TextBlock
                {
                    Text = val,
                    FontSize = mono ? 12 : 12.5,
                    Foreground = tx,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = mono ? monoFont : FontFamily
                };
                Grid.SetColumn(lbl, 0);
                Grid.SetColumn(vText, 1);
                grid.Children.Add(lbl);
                grid.Children.Add(vText);
                stack.Children.Add(grid);
            }

            card.Child = stack;
            SectionsContainer.Children.Add(card);
        }

        private IBrush TryFindBrush(string key, string fallbackHex)
        {
            if (this.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush b)
                return b;
            return Brush.Parse(fallbackHex);
        }

        private async void CopyText_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (Clipboard != null)
                {
                    await Clipboard.SetTextAsync(_plainTextSummary);
                    FooterFeedbackText.Text = "Copied config to clipboard.";
                }
            }
            catch { }
        }

        private void ExportJson_Click(object? sender, RoutedEventArgs e)
        {
            if (_job == null) return;
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "FilmrauschDITSuite",
                    "TransferConfigs");
                Directory.CreateDirectory(dir);
                string safe = string.Concat(_job.Name.Split(Path.GetInvalidFileNameChars())).Trim();
                if (string.IsNullOrWhiteSpace(safe)) safe = "Transfer";
                string path = Path.Combine(dir, $"{safe}_{DateTime.Now:yyyy-MM-dd_HHmmss}.json");
                string json = JsonSerializer.Serialize(new
                {
                    _job.Id,
                    _job.Name,
                    Type = _job.OriginTypeBadge,
                    _job.ProjectName,
                    _job.ShootDay,
                    Status = _job.Status.ToString(),
                    _job.StartedTimeLabel,
                    _job.VerificationMode,
                    Offload = _job.OffloadRequest,
                    SyncProfile = _job.MultiPeerProfile
                }, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
                FooterFeedbackText.Text = $"Saved JSON: {Path.GetFileName(path)}";
            }
            catch (Exception ex)
            {
                FooterFeedbackText.Text = $"Export failed: {ex.Message}";
            }
        }

        private void OpenDestination_Click(object? sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_primaryDestinationPath)) return;
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_primaryDestinationPath}\"") { UseShellExecute = true });
            }
            catch { }
        }

        private void Close_Click(object? sender, RoutedEventArgs e) => Close();
    }
}
