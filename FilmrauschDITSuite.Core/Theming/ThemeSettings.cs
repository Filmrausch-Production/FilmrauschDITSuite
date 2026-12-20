using System;

namespace FilmrauschDITSuite.Core.Theming
{
    public enum ThemeMode
    {
        Light,
        Dark,
        FollowWindows,
        BySun
    }

    public enum ResolvedTheme
    {
        Dark,
        Light
    }

    public enum SunScheduleMode
    {
        AutomaticSun,
        FixedTimes
    }

    public enum ManualHeaderSwitchPolicy
    {
        UntilNextScheduledSwitch,
        SwitchToFixedTheme
    }

    public sealed class ThemeSettings
    {
        public ThemeMode Mode { get; set; } = ThemeMode.Dark;
        public SunScheduleMode ScheduleMode { get; set; } = SunScheduleMode.AutomaticSun;

        // Default location matches Board 26 ("Neustrelitz, Germany")
        public string CityName { get; set; } = "Neustrelitz, Germany";
        public double Latitude { get; set; } = 53.3636;
        public double Longitude { get; set; } = 13.0638;
        public bool UseCustomCoordinates { get; set; } = false;

        // Offsets in minutes relative to official sunrise / sunset
        public int SunriseOffsetMinutes { get; set; } = 0;
        public int SunsetOffsetMinutes { get; set; } = -30;

        // Fixed time schedule (HH:mm in local time) — also used as polar day/night fallback
        public string FixedLightStartTime { get; set; } = "07:00";
        public string FixedDarkStartTime { get; set; } = "20:00";

        // Behavior of the quick 3-way switch in the top header
        public ManualHeaderSwitchPolicy HeaderSwitchPolicy { get; set; } = ManualHeaderSwitchPolicy.UntilNextScheduledSwitch;

        // Appearance options (Board 26)
        public bool TitleBarFollowsTheme { get; set; } = true;
        public bool SwitchWithoutRestart { get; set; } = true;
        public bool PdfReportsAlwaysLight { get; set; } = true;
        public bool HigherContrast { get; set; } = false;

        // Temporary manual override (when HeaderSwitchPolicy == UntilNextScheduledSwitch)
        public ResolvedTheme? TemporaryOverrideTheme { get; set; }
        public DateTimeOffset? TemporaryOverrideExpiresUtc { get; set; }

        public ThemeSettings Clone()
        {
            return new ThemeSettings
            {
                Mode = Mode,
                ScheduleMode = ScheduleMode,
                CityName = CityName,
                Latitude = Latitude,
                Longitude = Longitude,
                UseCustomCoordinates = UseCustomCoordinates,
                SunriseOffsetMinutes = SunriseOffsetMinutes,
                SunsetOffsetMinutes = SunsetOffsetMinutes,
                FixedLightStartTime = FixedLightStartTime,
                FixedDarkStartTime = FixedDarkStartTime,
                HeaderSwitchPolicy = HeaderSwitchPolicy,
                TitleBarFollowsTheme = TitleBarFollowsTheme,
                SwitchWithoutRestart = SwitchWithoutRestart,
                PdfReportsAlwaysLight = PdfReportsAlwaysLight,
                HigherContrast = HigherContrast,
                TemporaryOverrideTheme = TemporaryOverrideTheme,
                TemporaryOverrideExpiresUtc = TemporaryOverrideExpiresUtc
            };
        }
    }
}
