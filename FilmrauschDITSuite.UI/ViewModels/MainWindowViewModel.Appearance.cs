using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FilmrauschDITSuite.Core.Theming;
using FilmrauschDITSuite.UI.Services;

namespace FilmrauschDITSuite.UI.ViewModels
{
    public partial class MainWindowViewModel
    {
        // --- APPEARANCE & THEME ENGINE (Board 26 / Phase 0) ---

        [ObservableProperty] private int _settingsHubSectionIndex = 0; // 0=Appearance, 1=General, 2=Verification, 3=Updates
        public bool IsSettingsAppearanceSection => SettingsHubSectionIndex == 0;
        public bool IsSettingsGeneralSection => SettingsHubSectionIndex == 1;
        public bool IsSettingsVerificationSection => SettingsHubSectionIndex == 2;
        public bool IsSettingsUpdatesSection => SettingsHubSectionIndex == 3;

        partial void OnSettingsHubSectionIndexChanged(int value)
        {
            OnPropertyChanged(nameof(IsSettingsAppearanceSection));
            OnPropertyChanged(nameof(IsSettingsGeneralSection));
            OnPropertyChanged(nameof(IsSettingsVerificationSection));
            OnPropertyChanged(nameof(IsSettingsUpdatesSection));
        }

        [RelayCommand]
        private void SelectSettingsHubSection(string? indexStr)
        {
            if (int.TryParse(indexStr, out int idx)) SettingsHubSectionIndex = idx;
        }

        [ObservableProperty] private ThemeMode _appearanceThemeMode = ThemeMode.Dark;
        [ObservableProperty] private SunScheduleMode _appearanceScheduleMode = SunScheduleMode.AutomaticSun;
        [ObservableProperty] private string _appearanceCitySearch = string.Empty;
        [ObservableProperty] private CityLocation? _appearanceSelectedCity;
        [ObservableProperty] private bool _appearanceUseCustomCoordinates = false;
        [ObservableProperty] private string _appearanceLatitudeText = "53.3636";
        [ObservableProperty] private string _appearanceLongitudeText = "13.0638";
        [ObservableProperty] private int _appearanceSunriseOffsetMinutes = 0;
        [ObservableProperty] private int _appearanceSunsetOffsetMinutes = -30;
        [ObservableProperty] private string _appearanceFixedLightStart = "07:00";
        [ObservableProperty] private string _appearanceFixedDarkStart = "20:00";
        [ObservableProperty] private ManualHeaderSwitchPolicy _appearanceHeaderSwitchPolicy = ManualHeaderSwitchPolicy.UntilNextScheduledSwitch;
        [ObservableProperty] private bool _appearanceTitleBarFollowsTheme = true;
        [ObservableProperty] private bool _appearanceSwitchWithoutRestart = true;
        [ObservableProperty] private bool _appearancePdfReportsAlwaysLight = true;
        [ObservableProperty] private bool _appearanceHigherContrast = false;

        // Live 24h schedule summary & timeline bar bindings (Board 26)
        [ObservableProperty] private string _appearanceScheduleSummary = "Light 08:21 → Dark 15:18 (Neustrelitz)";
        [ObservableProperty] private string _appearanceLightStartLabel = "08:21";
        [ObservableProperty] private string _appearanceDarkStartLabel = "15:18";
        [ObservableProperty] private string _appearanceNowLabel = "Now";
        [ObservableProperty] private double _appearanceNightBeforeWidth = 140;
        [ObservableProperty] private double _appearanceDaySpanWidth = 180;
        [ObservableProperty] private double _appearanceNightAfterWidth = 140;
        [ObservableProperty] private double _appearanceNowMarkerLeft = 220;

        // Top bar 3-way switch active states
        [ObservableProperty] private bool _isHeaderThemeLightActive;
        [ObservableProperty] private bool _isHeaderThemeAutoActive;
        [ObservableProperty] private bool _isHeaderThemeDarkActive = true;
        [ObservableProperty] private string _headerThemeTooltip = "Theme: Dark";

        public ObservableCollection<CityLocation> FilteredAppearanceCities { get; } = new(CityCatalog.Cities);

        public int[] AppearanceOffsetChoices { get; } = { -60, -45, -30, -15, 0, 15, 30, 45, 60 };

        public bool IsThemeLightSelected => AppearanceThemeMode == ThemeMode.Light;
        public bool IsThemeDarkSelected => AppearanceThemeMode == ThemeMode.Dark;
        public bool IsThemeFollowWindowsSelected => AppearanceThemeMode == ThemeMode.FollowWindows;
        public bool IsThemeBySunSelected => AppearanceThemeMode == ThemeMode.BySun;

        public bool IsScheduleAutomaticSun
        {
            get => AppearanceScheduleMode == SunScheduleMode.AutomaticSun;
            set
            {
                if (value && AppearanceScheduleMode != SunScheduleMode.AutomaticSun)
                {
                    AppearanceScheduleMode = SunScheduleMode.AutomaticSun;
                }
            }
        }

        public bool IsScheduleFixedTimes
        {
            get => AppearanceScheduleMode == SunScheduleMode.FixedTimes;
            set
            {
                if (value && AppearanceScheduleMode != SunScheduleMode.FixedTimes)
                {
                    AppearanceScheduleMode = SunScheduleMode.FixedTimes;
                }
            }
        }

        public bool IsHeaderPolicyTemporary
        {
            get => AppearanceHeaderSwitchPolicy == ManualHeaderSwitchPolicy.UntilNextScheduledSwitch;
            set
            {
                if (value && AppearanceHeaderSwitchPolicy != ManualHeaderSwitchPolicy.UntilNextScheduledSwitch)
                {
                    AppearanceHeaderSwitchPolicy = ManualHeaderSwitchPolicy.UntilNextScheduledSwitch;
                }
            }
        }

        public bool IsHeaderPolicyFixed
        {
            get => AppearanceHeaderSwitchPolicy == ManualHeaderSwitchPolicy.SwitchToFixedTheme;
            set
            {
                if (value && AppearanceHeaderSwitchPolicy != ManualHeaderSwitchPolicy.SwitchToFixedTheme)
                {
                    AppearanceHeaderSwitchPolicy = ManualHeaderSwitchPolicy.SwitchToFixedTheme;
                }
            }
        }

        partial void OnAppearanceThemeModeChanged(ThemeMode value)
        {
            OnPropertyChanged(nameof(IsThemeLightSelected));
            OnPropertyChanged(nameof(IsThemeDarkSelected));
            OnPropertyChanged(nameof(IsThemeFollowWindowsSelected));
            OnPropertyChanged(nameof(IsThemeBySunSelected));
            PreviewAppearanceLive();
        }

        partial void OnAppearanceScheduleModeChanged(SunScheduleMode value)
        {
            OnPropertyChanged(nameof(IsScheduleAutomaticSun));
            OnPropertyChanged(nameof(IsScheduleFixedTimes));
            PreviewAppearanceLive();
        }

        partial void OnAppearanceHeaderSwitchPolicyChanged(ManualHeaderSwitchPolicy value)
        {
            OnPropertyChanged(nameof(IsHeaderPolicyTemporary));
            OnPropertyChanged(nameof(IsHeaderPolicyFixed));
        }

        partial void OnAppearanceCitySearchChanged(string value)
        {
            var matches = CityCatalog.Search(value);
            FilteredAppearanceCities.Clear();
            foreach (var c in matches) FilteredAppearanceCities.Add(c);
        }

        partial void OnAppearanceSelectedCityChanged(CityLocation? value)
        {
            if (value != null && !AppearanceUseCustomCoordinates)
            {
                AppearanceLatitudeText = value.Latitude.ToString("0.####", CultureInfo.InvariantCulture);
                AppearanceLongitudeText = value.Longitude.ToString("0.####", CultureInfo.InvariantCulture);
                PreviewAppearanceLive();
            }
        }

        partial void OnAppearanceUseCustomCoordinatesChanged(bool value) => PreviewAppearanceLive();
        partial void OnAppearanceLatitudeTextChanged(string value) => PreviewAppearanceLive();
        partial void OnAppearanceLongitudeTextChanged(string value) => PreviewAppearanceLive();
        partial void OnAppearanceSunriseOffsetMinutesChanged(int value) => PreviewAppearanceLive();
        partial void OnAppearanceSunsetOffsetMinutesChanged(int value) => PreviewAppearanceLive();
        partial void OnAppearanceFixedLightStartChanged(string value) => PreviewAppearanceLive();
        partial void OnAppearanceFixedDarkStartChanged(string value) => PreviewAppearanceLive();
        partial void OnAppearanceTitleBarFollowsThemeChanged(bool value) => PreviewAppearanceLive();
        partial void OnAppearanceHigherContrastChanged(bool value) => PreviewAppearanceLive();

        [RelayCommand]
        private void SelectThemeMode(string? modeName)
        {
            if (Enum.TryParse<ThemeMode>(modeName, ignoreCase: true, out var parsed))
            {
                AppearanceThemeMode = parsed;
            }
        }

        [RelayCommand]
        private void QuickSwitchTheme(string? choice)
        {
            ResolvedTheme? target = choice?.ToLowerInvariant() switch
            {
                "light" => ResolvedTheme.Light,
                "dark" => ResolvedTheme.Dark,
                _ => null // "auto"
            };

            var updated = AppThemeService.Instance.ApplyQuickHeaderSwitch(target);
            var settings = _stateManager.LoadSettings();
            settings.Theme = updated;
            _stateManager.SaveSettings(settings);
            LoadAppearanceSettingsIntoEditor(updated);
            RefreshHeaderThemeSwitchState();
        }

        private bool _isLoadingAppearanceEditor;

        public void LoadAppearanceSettingsIntoEditor(ThemeSettings? theme)
        {
            _isLoadingAppearanceEditor = true;
            try
            {
                var t = theme ?? new ThemeSettings();
                AppearanceThemeMode = t.Mode;
                AppearanceScheduleMode = t.ScheduleMode;
                AppearanceUseCustomCoordinates = t.UseCustomCoordinates;
                AppearanceLatitudeText = t.Latitude.ToString("0.####", CultureInfo.InvariantCulture);
                AppearanceLongitudeText = t.Longitude.ToString("0.####", CultureInfo.InvariantCulture);
                AppearanceSelectedCity = CityCatalog.FindByDisplayName(t.CityName) ?? CityCatalog.Cities[0];
                AppearanceSunriseOffsetMinutes = t.SunriseOffsetMinutes;
                AppearanceSunsetOffsetMinutes = t.SunsetOffsetMinutes;
                AppearanceFixedLightStart = string.IsNullOrWhiteSpace(t.FixedLightStartTime) ? "07:00" : t.FixedLightStartTime;
                AppearanceFixedDarkStart = string.IsNullOrWhiteSpace(t.FixedDarkStartTime) ? "20:00" : t.FixedDarkStartTime;
                AppearanceHeaderSwitchPolicy = t.HeaderSwitchPolicy;
                AppearanceTitleBarFollowsTheme = t.TitleBarFollowsTheme;
                AppearanceSwitchWithoutRestart = t.SwitchWithoutRestart;
                AppearancePdfReportsAlwaysLight = t.PdfReportsAlwaysLight;
                AppearanceHigherContrast = t.HigherContrast;
            }
            finally
            {
                _isLoadingAppearanceEditor = false;
            }

            UpdateAppearanceTimelinePreview(BuildThemeSettingsFromEditor());
            RefreshHeaderThemeSwitchState();
        }

        public ThemeSettings BuildThemeSettingsFromEditor()
        {
            double lat = double.TryParse(AppearanceLatitudeText?.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double parsedLat)
                ? Math.Clamp(parsedLat, -89.9, 89.9)
                : 53.3636;
            double lon = double.TryParse(AppearanceLongitudeText?.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double parsedLon)
                ? Math.Clamp(parsedLon, -180.0, 180.0)
                : 13.0638;

            string cityName = AppearanceUseCustomCoordinates
                ? $"Custom ({lat:0.##}, {lon:0.##})"
                : (AppearanceSelectedCity?.DisplayName ?? "Neustrelitz, Germany");

            return new ThemeSettings
            {
                Mode = AppearanceThemeMode,
                ScheduleMode = AppearanceScheduleMode,
                CityName = cityName,
                Latitude = lat,
                Longitude = lon,
                UseCustomCoordinates = AppearanceUseCustomCoordinates,
                SunriseOffsetMinutes = AppearanceSunriseOffsetMinutes,
                SunsetOffsetMinutes = AppearanceSunsetOffsetMinutes,
                FixedLightStartTime = AppearanceFixedLightStart?.Trim() ?? "07:00",
                FixedDarkStartTime = AppearanceFixedDarkStart?.Trim() ?? "20:00",
                HeaderSwitchPolicy = AppearanceHeaderSwitchPolicy,
                TitleBarFollowsTheme = AppearanceTitleBarFollowsTheme,
                SwitchWithoutRestart = AppearanceSwitchWithoutRestart,
                PdfReportsAlwaysLight = AppearancePdfReportsAlwaysLight,
                HigherContrast = AppearanceHigherContrast
            };
        }

        private void PreviewAppearanceLive()
        {
            if (_isLoadingAppearanceEditor) return;
            var candidate = BuildThemeSettingsFromEditor();
            UpdateAppearanceTimelinePreview(candidate);

            if (AppearanceSwitchWithoutRestart)
            {
                AppThemeService.Instance.ApplySettings(candidate);
                RefreshHeaderThemeSwitchState();
            }
        }

        private void UpdateAppearanceTimelinePreview(ThemeSettings settings)
        {
            var now = DateTimeOffset.Now;
            var previewSettings = settings.Clone();
            previewSettings.Mode = ThemeMode.BySun;
            var res = ThemeScheduleEngine.ThemeAt(now, previewSettings, AppThemeService.DetectOsTheme());

            const double barTotalWidth = 460.0;
            double lightMin = (res.LightStartsAt?.TimeOfDay ?? new TimeSpan(7, 0, 0)).TotalMinutes;
            double darkMin = (res.DarkStartsAt?.TimeOfDay ?? new TimeSpan(20, 0, 0)).TotalMinutes;
            lightMin = Math.Clamp(lightMin, 0, 1440);
            darkMin = Math.Clamp(darkMin, lightMin + 15, 1440);

            AppearanceLightStartLabel = res.LightStartsAt?.ToString("HH:mm") ?? "07:00";
            AppearanceDarkStartLabel = res.DarkStartsAt?.ToString("HH:mm") ?? "20:00";
            AppearanceNowLabel = $"Now ({now:HH:mm})";

            AppearanceNightBeforeWidth = Math.Max(8, (lightMin / 1440.0) * barTotalWidth);
            AppearanceDaySpanWidth = Math.Max(12, ((darkMin - lightMin) / 1440.0) * barTotalWidth);
            AppearanceNightAfterWidth = Math.Max(8, ((1440.0 - darkMin) / 1440.0) * barTotalWidth);
            AppearanceNowMarkerLeft = Math.Clamp((now.TimeOfDay.TotalMinutes / 1440.0) * barTotalWidth, 2, barTotalWidth - 4);

            string polarNote = res.IsPolarDay ? " · Polar day fallback" : res.IsPolarNight ? " · Polar night fallback" : "";
            AppearanceScheduleSummary =
                $"Today: Light at {AppearanceLightStartLabel} → Dark at {AppearanceDarkStartLabel} ({settings.CityName}{polarNote})";
        }

        public void RefreshHeaderThemeSwitchState()
        {
            var s = AppThemeService.Instance.CurrentSettings;
            var res = AppThemeService.Instance.LastResolution;

            bool isAuto = (s.Mode is ThemeMode.BySun or ThemeMode.FollowWindows) && !res.IsTemporaryOverrideActive;
            IsHeaderThemeAutoActive = isAuto;
            IsHeaderThemeLightActive = !isAuto && res.Theme == ResolvedTheme.Light;
            IsHeaderThemeDarkActive = !isAuto && res.Theme == ResolvedTheme.Dark;

            HeaderThemeTooltip = s.Mode switch
            {
                ThemeMode.Light => "Theme: Light (fixed)",
                ThemeMode.Dark => "Theme: Dark (fixed)",
                ThemeMode.FollowWindows => res.IsTemporaryOverrideActive
                    ? $"Theme: {res.Theme} (temporary override — Windows mode)"
                    : $"Theme: Follow Windows ({res.Theme})",
                ThemeMode.BySun => res.IsTemporaryOverrideActive
                    ? $"Theme: {res.Theme} (until {res.NextSwitchAt?.ToLocalTime():HH:mm})"
                    : $"Theme: By sun ({res.Theme} · next switch {res.NextSwitchAt?.ToLocalTime():HH:mm})",
                _ => $"Theme: {res.Theme}"
            };
        }
    }
}
