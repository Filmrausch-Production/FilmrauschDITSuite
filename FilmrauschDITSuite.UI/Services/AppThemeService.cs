using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Theming;

namespace FilmrauschDITSuite.UI.Services
{
    /// <summary>
    /// Live theme coordinator for Light, Dark, Follow Windows, and By-Sun modes.
    /// Applies theme synchronously before the first window paints (zero startup flash),
    /// keeps Windows native title bars in sync via DwmSetWindowAttribute, and watches
    /// OS theme changes + solar/fixed schedules without requiring an app restart.
    /// </summary>
    public sealed class AppThemeService : IDisposable
    {
        public static AppThemeService Instance { get; } = new();

        private readonly List<WeakReference<Window>> _windows = new();
        private DispatcherTimer? _scheduleTimer;
        private ThemeSettings _settings = new();
        private bool _platformHooked;

        public ThemeSettings CurrentSettings => _settings;
        public ThemeResolution LastResolution { get; private set; } =
            new(ResolvedTheme.Dark, null, null, null, null, null, false, false, false);

        public event Action<ThemeResolution>? ThemeChanged;

        private AppThemeService() { }

        /// <summary>
        /// Reads saved ThemeSettings from AppData synchronously before the first window is created.
        /// </summary>
        public void InitializeBeforeFirstWindow()
        {
            _settings = LoadThemeSettingsFromDisk();
            ApplyNow();
            EnsureSchedulerAndPlatformHooks();
        }

        public void ApplySettings(ThemeSettings settings)
        {
            _settings = settings?.Clone() ?? new ThemeSettings();
            ApplyNow();
            EnsureSchedulerAndPlatformHooks();
        }

        /// <summary>
        /// Handles clicks on the 3-way header theme switch (Light / Auto / Dark).
        /// </summary>
        public ThemeSettings ApplyQuickHeaderSwitch(ResolvedTheme? targetTheme)
        {
            var next = _settings.Clone();
            var now = DateTimeOffset.Now;

            if (targetTheme is null)
            {
                // Auto button (◐): clear any temporary override; if currently fixed Light/Dark, switch to BySun
                next.TemporaryOverrideTheme = null;
                next.TemporaryOverrideExpiresUtc = null;
                if (next.Mode is ThemeMode.Light or ThemeMode.Dark)
                {
                    next.Mode = ThemeMode.BySun;
                }
            }
            else if (next.Mode is ThemeMode.BySun or ThemeMode.FollowWindows
                     && next.HeaderSwitchPolicy == ManualHeaderSwitchPolicy.UntilNextScheduledSwitch)
            {
                // Keep choice until next scheduled switch (or 12 hours for FollowWindows)
                var baseRes = ThemeScheduleEngine.ThemeAt(
                    now,
                    new ThemeSettings
                    {
                        Mode = next.Mode,
                        ScheduleMode = next.ScheduleMode,
                        Latitude = next.Latitude,
                        Longitude = next.Longitude,
                        SunriseOffsetMinutes = next.SunriseOffsetMinutes,
                        SunsetOffsetMinutes = next.SunsetOffsetMinutes,
                        FixedLightStartTime = next.FixedLightStartTime,
                        FixedDarkStartTime = next.FixedDarkStartTime
                    },
                    DetectOsTheme());

                if (baseRes.Theme == targetTheme.Value)
                {
                    // User picked the already-scheduled theme -> clear override
                    next.TemporaryOverrideTheme = null;
                    next.TemporaryOverrideExpiresUtc = null;
                }
                else
                {
                    next.TemporaryOverrideTheme = targetTheme.Value;
                    next.TemporaryOverrideExpiresUtc = baseRes.NextSwitchAt ?? now.AddHours(12);
                }
            }
            else
            {
                // Switch to a fixed theme
                next.Mode = targetTheme.Value == ResolvedTheme.Light ? ThemeMode.Light : ThemeMode.Dark;
                next.TemporaryOverrideTheme = null;
                next.TemporaryOverrideExpiresUtc = null;
            }

            _settings = next;
            ApplyNow();
            return _settings.Clone();
        }

        public void RegisterWindow(Window window)
        {
            if (window == null) return;

            CleanupDeadWindows();
            _windows.Add(new WeakReference<Window>(window));

            // Apply immediately if handle exists, and also on Opened
            ApplyTitleBarToWindow(window, LastResolution.Theme);
            window.Opened += (_, _) => ApplyTitleBarToWindow(window, LastResolution.Theme);
        }

        public void ApplyNow()
        {
            var osTheme = DetectOsTheme();
            var resolution = ThemeScheduleEngine.ThemeAt(DateTimeOffset.Now, _settings, osTheme);

            // Auto-clear expired temporary override cleanly
            if (_settings.TemporaryOverrideTheme is not null && !resolution.IsTemporaryOverrideActive)
            {
                _settings.TemporaryOverrideTheme = null;
                _settings.TemporaryOverrideExpiresUtc = null;
            }

            LastResolution = resolution;

            var app = Application.Current;
            if (app != null)
            {
                var variant = resolution.Theme == ResolvedTheme.Light
                    ? ThemeVariant.Light
                    : ThemeVariant.Dark;

                if (app.RequestedThemeVariant != variant)
                {
                    app.RequestedThemeVariant = variant;
                }

                ApplyHigherContrastOverrides(app, resolution.Theme, _settings.HigherContrast);
            }

            CleanupDeadWindows();
            foreach (var weak in _windows)
            {
                if (weak.TryGetTarget(out var win))
                {
                    ApplyTitleBarToWindow(win, resolution.Theme);
                }
            }

            ThemeChanged?.Invoke(resolution);
        }

        private static void ApplyHigherContrastOverrides(Application app, ResolvedTheme theme, bool higherContrast)
        {
            if (!higherContrast)
            {
                app.Resources.Remove("LnBrush");
                app.Resources.Remove("Ln2Brush");
                app.Resources.Remove("Tx2Brush");
                return;
            }

            if (theme == ResolvedTheme.Dark)
            {
                app.Resources["LnBrush"] = new SolidColorBrush(Color.Parse("#364863"));
                app.Resources["Ln2Brush"] = new SolidColorBrush(Color.Parse("#4B6285"));
                app.Resources["Tx2Brush"] = new SolidColorBrush(Color.Parse("#BCC7D9"));
            }
            else
            {
                app.Resources["LnBrush"] = new SolidColorBrush(Color.Parse("#B8B09C"));
                app.Resources["Ln2Brush"] = new SolidColorBrush(Color.Parse("#8E8570"));
                app.Resources["Tx2Brush"] = new SolidColorBrush(Color.Parse("#344054"));
            }
        }

        private void EnsureSchedulerAndPlatformHooks()
        {
            if (!_platformHooked && Application.Current?.PlatformSettings is { } platform)
            {
                _platformHooked = true;
                platform.ColorValuesChanged += (_, _) =>
                {
                    if (_settings.Mode == ThemeMode.FollowWindows)
                    {
                        Dispatcher.UIThread.Post(ApplyNow);
                    }
                };
            }

            if (_scheduleTimer == null)
            {
                _scheduleTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(30)
                };
                _scheduleTimer.Tick += (_, _) =>
                {
                    if (_settings.Mode == ThemeMode.BySun || _settings.TemporaryOverrideTheme is not null)
                    {
                        var prev = LastResolution.Theme;
                        var prevOverride = LastResolution.IsTemporaryOverrideActive;
                        var next = ThemeScheduleEngine.ThemeAt(DateTimeOffset.Now, _settings, DetectOsTheme());
                        if (next.Theme != prev || next.IsTemporaryOverrideActive != prevOverride)
                        {
                            ApplyNow();
                        }
                    }
                };
                _scheduleTimer.Start();
            }
        }

        public static ResolvedTheme DetectOsTheme()
        {
            try
            {
                var colorValues = Application.Current?.PlatformSettings?.GetColorValues();
                if (colorValues?.ThemeVariant == PlatformThemeVariant.Light)
                    return ResolvedTheme.Light;
                if (colorValues?.ThemeVariant == PlatformThemeVariant.Dark)
                    return ResolvedTheme.Dark;
            }
            catch { }
            return ResolvedTheme.Dark;
        }

        private void ApplyTitleBarToWindow(Window window, ResolvedTheme theme)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (handle == IntPtr.Zero) return;

                bool useDarkTitleBar = _settings.TitleBarFollowsTheme
                    ? theme == ResolvedTheme.Dark
                    : DetectOsTheme() == ResolvedTheme.Dark;

                int darkFlag = useDarkTitleBar ? 1 : 0;
                // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Windows 10 20H1+ & Windows 11), fallback 19
                if (DwmSetWindowAttribute(handle, 20, ref darkFlag, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(handle, 19, ref darkFlag, sizeof(int));
                }
            }
            catch { }
        }

        private static ThemeSettings LoadThemeSettingsFromDisk()
        {
            try
            {
                string path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "FilmrauschDITSuite",
                    "settings.json");

                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                    if (loaded?.Theme != null)
                        return loaded.Theme.Clone();
                }
            }
            catch { }
            return new ThemeSettings();
        }

        private void CleanupDeadWindows()
        {
            _windows.RemoveAll(w => !w.TryGetTarget(out _));
        }

        public void Dispose()
        {
            _scheduleTimer?.Stop();
            _scheduleTimer = null;
        }

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    }
}
