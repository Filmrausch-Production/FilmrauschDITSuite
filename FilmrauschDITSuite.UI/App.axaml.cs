using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using FilmrauschDITSuite.Hardware;
using FilmrauschDITSuite.UI.ViewModels;
using FilmrauschDITSuite.UI.Views;

namespace FilmrauschDITSuite.UI;

public partial class App : Application
{
    private TrayIcon? _trayIcon;
    private MainWindow? _mainWindow;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            bool startInBackground = desktop.Args?.Any(a =>
                string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)) == true;

            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var vm = new MainWindowViewModel();
            _mainWindow = new MainWindow { DataContext = vm };

            vm.BackgroundNotificationRequested += msg =>
            {
                if (_mainWindow != null && !_mainWindow.IsVisible)
                {
                    _mainWindow.NotifyMinimizedToTray(msg);
                }
            };

            vm.RequestHideToTray += () =>
            {
                if (_mainWindow != null)
                {
                    _mainWindow.Hide();
                    _mainWindow.NotifyMinimizedToTray("Active transfer continues safely in the background.");
                }
            };

            vm.RequestForceExitApplication += () =>
            {
                if (_mainWindow != null)
                {
                    _mainWindow.AllowExplicitClose = true;
                    _trayIcon?.Dispose();
                    _trayIcon = null;
                    _mainWindow.Close();
                }
                desktop.Shutdown();
            };

            SetupTrayIcon(desktop, _mainWindow);

            // When a second launch attempt occurs, bring this existing instance to the front!
            Program.StartActivationListener(() => Dispatcher.UIThread.Post(() =>
            {
                if (_mainWindow != null)
                {
                    RestoreMainWindow(_mainWindow);
                }
            }));

            if (startInBackground)
            {
                // Keep window hidden on Windows startup; Watchdogs are already running in the background!
                desktop.MainWindow = _mainWindow;
                _mainWindow.ShowInTaskbar = false;
                _mainWindow.WindowState = WindowState.Minimized;
                _mainWindow.Opened += OnBackgroundStartupOpened;
            }
            else
            {
                desktop.MainWindow = _mainWindow;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnBackgroundStartupOpened(object? sender, EventArgs e)
    {
        if (_mainWindow == null) return;
        _mainWindow.Opened -= OnBackgroundStartupOpened;
        _mainWindow.Hide();
        _mainWindow.ShowInTaskbar = true;
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.NotifyMinimizedToTray("Filmrausch DIT Suite started in background — active Watchdog syncs are running.");
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, MainWindow mainWindow)
    {
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://FilmrauschDITSuite.UI/Assets/filmrausch.ico"));
            var openItem = new NativeMenuItem("Open Filmrausch DIT Suite");
            openItem.Click += (_, _) => RestoreMainWindow(mainWindow);

            var exitItem = new NativeMenuItem("Exit Completely");
            exitItem.Click += (_, _) =>
            {
                if (mainWindow.DataContext is MainWindowViewModel vm && vm.HasAnyRunningOrQueuedWork)
                {
                    RestoreMainWindow(mainWindow);
                    vm.PromptExitDuringTransfer();
                    return;
                }

                mainWindow.AllowExplicitClose = true;
                _trayIcon?.Dispose();
                _trayIcon = null;
                mainWindow.Close();
                desktop.Shutdown();
            };

            var menu = new NativeMenu();
            menu.Items.Add(openItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exitItem);

            _trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = "Filmrausch DIT Suite — Running in Background",
                Menu = menu,
                IsVisible = true
            };
            _trayIcon.Clicked += (_, _) => RestoreMainWindow(mainWindow);

            var icons = new TrayIcons { _trayIcon };
            TrayIcon.SetIcons(this, icons);
        }
        catch { }
    }

    public static void RestoreMainWindow(MainWindow mainWindow)
    {
        mainWindow.ShowInTaskbar = true;
        if (!mainWindow.IsVisible) mainWindow.Show();
        if (mainWindow.WindowState == WindowState.Minimized) mainWindow.WindowState = WindowState.Normal;
        mainWindow.Activate();
        // Brief Topmost pulse ensures Windows brings the restored tray window reliably to the foreground
        mainWindow.Topmost = true;
        mainWindow.Topmost = false;
    }
}