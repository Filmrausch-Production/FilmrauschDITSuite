using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using FilmrauschDITSuite.UI.Services;
using FilmrauschDITSuite.UI.ViewModels;
using FilmrauschDITSuite.UI.Views;

namespace FilmrauschDITSuite.UI;

public partial class App : Application
{
    private TrayIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _isShuttingDown;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Apply saved theme (Light / Dark / Follow Windows / By Sun) synchronously BEFORE first window paints (zero flash)
        AppThemeService.Instance.InitializeBeforeFirstWindow();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            bool startInBackground = desktop.Args?.Any(a =>
                string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)) == true;

            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            if (startInBackground)
            {
                // Background startup: no splash window, initialize quietly in the System Tray
                var vm = new MainWindowViewModel();
                InitializeMainWindow(desktop, vm, startInBackground: true);
            }
            else
            {
                // Normal startup: show animated Filmrausch Splash Screen immediately while initializing off-thread!
                var splash = new SplashWindow(
                    "Starting Filmrausch DIT Suite...",
                    "Initializing projects, hardware bay & sync profiles...");
                AppThemeService.Instance.RegisterWindow(splash);
                desktop.MainWindow = splash;
                splash.Show();

                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await Task.Delay(60); // Let splash render first frame cleanly
                        var vm = await Task.Run(() => new MainWindowViewModel());
                        splash.UpdateStatus("Opening workspace...", "Preparing Hardware Bay & Sync Profiles...");
                        await Task.Delay(80);
                        InitializeMainWindow(desktop, vm, startInBackground: false);
                        _mainWindow?.Show();
                        _mainWindow?.Activate();
                    }
                    finally
                    {
                        splash.Close();
                    }
                });
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void InitializeMainWindow(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindowViewModel vm,
        bool startInBackground)
    {
        _mainWindow = new MainWindow { DataContext = vm };
        AppThemeService.Instance.RegisterWindow(_mainWindow);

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

        vm.RequestForceExitApplication += () => _ = BeginGracefulShutdownAsync(desktop);

        // Handle deep-link from https://dit.filmrausch-production.com/p/{shareId}:
        // filmrausch-dit://import?url=<encodeURIComponent(fullUrlWithFragment)>
        string? deepLinkArg = desktop.Args?.FirstOrDefault(a =>
            a.StartsWith("filmrausch-dit://", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(deepLinkArg))
        {
            TryHandleDeepLink(vm, deepLinkArg);
        }

        SetupTrayIcon(desktop, _mainWindow);

        // When a second launch attempt occurs (or a filmrausch-dit:// deep link is clicked), bring this instance to front!
        Program.StartActivationListener(
            () => Dispatcher.UIThread.Post(() =>
            {
                if (_mainWindow != null && !_isShuttingDown)
                {
                    RestoreMainWindow(_mainWindow);
                }
            }),
            deepLink => Dispatcher.UIThread.Post(() =>
            {
                if (_mainWindow != null && !_isShuttingDown)
                {
                    RestoreMainWindow(_mainWindow);
                    vm.HandleIncomingDeepLink(deepLink);
                }
            }));

        desktop.MainWindow = _mainWindow;

        if (startInBackground)
        {
            _mainWindow.ShowInTaskbar = false;
            _mainWindow.WindowState = WindowState.Minimized;
            _mainWindow.Opened += OnBackgroundStartupOpened;
            _mainWindow.Show();
        }
    }

    public async Task BeginGracefulShutdownAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        var closingSplash = new SplashWindow(
            "Closing Filmrausch DIT Suite...",
            "Stopping Watchdogs & safely releasing hardware handles...");
        AppThemeService.Instance.RegisterWindow(closingSplash);
        closingSplash.Show();

        try
        {
            Program.StopActivationListener();

            if (_mainWindow != null)
            {
                _mainWindow.Hide();
                var vmToDispose = _mainWindow.DetachViewModelForAsyncShutdown();
                await Task.Delay(60); // Let animated closing popup render immediately
                if (vmToDispose != null)
                {
                    // Bound disposal to 3 seconds so a stuck COM/filesystem handle can NEVER freeze shutdown
                    var disposeTask = Task.Run(() =>
                    {
                        try { vmToDispose.Dispose(); } catch { }
                    });
                    await Task.WhenAny(disposeTask, Task.Delay(3000));
                }
                _mainWindow.AllowExplicitClose = true;
                try { _mainWindow.Close(); } catch { }
            }

            if (_trayIcon != null)
            {
                try { _trayIcon.IsVisible = false; } catch { }
                try { TrayIcon.SetIcons(this, new TrayIcons()); } catch { }
                try { _trayIcon.Dispose(); } catch { }
                _trayIcon = null;
            }
        }
        finally
        {
            try { closingSplash.Close(); } catch { }
            desktop.Shutdown(0);

            // Hard-exit backstop: if any native Win32/COM/Avalonia thread refuses to unwind
            // after desktop.Shutdown(0), force clean process exit so zero zombie processes remain.
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                Environment.Exit(0);
            });
        }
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

    private static void TryHandleDeepLink(MainWindowViewModel vm, string deepLink)
    {
        try
        {
            var uri = new Uri(deepLink);
            string query = uri.Query.TrimStart('?');
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("url=", StringComparison.OrdinalIgnoreCase))
                {
                    string decoded = Uri.UnescapeDataString(part.Substring(4));
                    if (!string.IsNullOrWhiteSpace(decoded))
                    {
                        Dispatcher.UIThread.Post(() => vm.OpenImportShareWithUrl(decoded));
                    }
                    return;
                }
            }
        }
        catch { }
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, MainWindow mainWindow)
    {
        try
        {
            string asmName = typeof(App).Assembly.GetName().Name ?? "FilmrauschDITSuite";
            using var iconStream = AssetLoader.Open(new Uri($"avares://{asmName}/Assets/filmrausch.ico"));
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

                _ = BeginGracefulShutdownAsync(desktop);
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