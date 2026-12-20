using System;
using System.Globalization;

namespace FilmrauschDITSuite.Core.Theming
{
    public sealed record SolarWindow(
        DateTimeOffset? Sunrise,
        DateTimeOffset? Sunset,
        bool IsPolarDay,
        bool IsPolarNight);

    public sealed record ThemeResolution(
        ResolvedTheme Theme,
        DateTimeOffset? NextSwitchAt,
        DateTimeOffset? LightStartsAt,
        DateTimeOffset? DarkStartsAt,
        DateTimeOffset? RawSunrise,
        DateTimeOffset? RawSunset,
        bool IsPolarDay,
        bool IsPolarNight,
        bool IsTemporaryOverrideActive);

    /// <summary>
    /// Pure, deterministic theme scheduler supporting Light, Dark, Follow Windows, and By-Sun
    /// (NOAA solar sunrise/sunset calculation with polar fallback, DST/timezone safety, and temporary manual override).
    /// </summary>
    public static class ThemeScheduleEngine
    {
        private const double OfficialZenithDegrees = 90.833;

        /// <summary>
        /// Pure function: resolves the active theme and next transition instant for a given timestamp and settings.
        /// </summary>
        public static ThemeResolution ThemeAt(
            DateTimeOffset now,
            ThemeSettings settings,
            ResolvedTheme osTheme = ResolvedTheme.Dark)
        {
            settings ??= new ThemeSettings();

            // Fixed Light / Dark modes
            if (settings.Mode == ThemeMode.Light)
            {
                return new ThemeResolution(ResolvedTheme.Light, null, null, null, null, null, false, false, false);
            }

            if (settings.Mode == ThemeMode.Dark)
            {
                return new ThemeResolution(ResolvedTheme.Dark, null, null, null, null, null, false, false, false);
            }

            // Follow Windows OS theme
            if (settings.Mode == ThemeMode.FollowWindows)
            {
                if (IsOverrideValid(now, settings))
                {
                    return new ThemeResolution(
                        settings.TemporaryOverrideTheme!.Value,
                        settings.TemporaryOverrideExpiresUtc,
                        null, null, null, null, false, false, true);
                }

                return new ThemeResolution(osTheme, null, null, null, null, null, false, false, false);
            }

            // Mode == ThemeMode.BySun (either AutomaticSun or FixedTimes)
            var (lightToday, darkToday, solarToday) = ComputeDayTransitions(now.Date, now.Offset, settings);
            var (lightTomorrow, _, _) = ComputeDayTransitions(now.Date.AddDays(1), now.Offset, settings);

            ResolvedTheme scheduledTheme;
            DateTimeOffset nextSwitch;

            if (lightToday <= darkToday)
            {
                // Standard day: Light from lightToday .. darkToday, Dark before lightToday or at/after darkToday
                if (now < lightToday)
                {
                    scheduledTheme = ResolvedTheme.Dark;
                    nextSwitch = lightToday;
                }
                else if (now < darkToday)
                {
                    scheduledTheme = ResolvedTheme.Light;
                    nextSwitch = darkToday;
                }
                else
                {
                    scheduledTheme = ResolvedTheme.Dark;
                    nextSwitch = lightTomorrow;
                }
            }
            else
            {
                // Inverted custom fixed times (e.g., light starts 22:00, dark starts 06:00)
                if (now < darkToday)
                {
                    scheduledTheme = ResolvedTheme.Light;
                    nextSwitch = darkToday;
                }
                else if (now < lightToday)
                {
                    scheduledTheme = ResolvedTheme.Dark;
                    nextSwitch = lightToday;
                }
                else
                {
                    scheduledTheme = ResolvedTheme.Light;
                    var (_, darkTomorrow, _) = ComputeDayTransitions(now.Date.AddDays(1), now.Offset, settings);
                    nextSwitch = darkTomorrow;
                }
            }

            if (IsOverrideValid(now, settings))
            {
                return new ThemeResolution(
                    settings.TemporaryOverrideTheme!.Value,
                    settings.TemporaryOverrideExpiresUtc,
                    lightToday,
                    darkToday,
                    solarToday.Sunrise,
                    solarToday.Sunset,
                    solarToday.IsPolarDay,
                    solarToday.IsPolarNight,
                    true);
            }

            return new ThemeResolution(
                scheduledTheme,
                nextSwitch,
                lightToday,
                darkToday,
                solarToday.Sunrise,
                solarToday.Sunset,
                solarToday.IsPolarDay,
                solarToday.IsPolarNight,
                false);
        }

        private static bool IsOverrideValid(DateTimeOffset now, ThemeSettings settings)
        {
            if (settings.TemporaryOverrideTheme is null) return false;
            if (settings.TemporaryOverrideExpiresUtc is null) return false;
            return now < settings.TemporaryOverrideExpiresUtc.Value;
        }

        private static (DateTimeOffset LightStart, DateTimeOffset DarkStart, SolarWindow Solar) ComputeDayTransitions(
            DateTime localDate,
            TimeSpan offset,
            ThemeSettings settings)
        {
            var fallbackLight = ParseTimeOfDay(settings.FixedLightStartTime, new TimeSpan(7, 0, 0));
            var fallbackDark = ParseTimeOfDay(settings.FixedDarkStartTime, new TimeSpan(20, 0, 0));

            if (settings.ScheduleMode == SunScheduleMode.FixedTimes)
            {
                var lightAt = new DateTimeOffset(localDate.Date + fallbackLight, offset);
                var darkAt = new DateTimeOffset(localDate.Date + fallbackDark, offset);
                return (lightAt, darkAt, new SolarWindow(null, null, false, false));
            }

            var solar = CalculateSolarWindow(localDate, offset, settings.Latitude, settings.Longitude);
            if (solar.IsPolarDay || solar.IsPolarNight || solar.Sunrise is null || solar.Sunset is null)
            {
                // Safe polar fallback to fixed times (default 07:00 / 20:00) so app never crashes or gets stuck
                var lightAt = new DateTimeOffset(localDate.Date + fallbackLight, offset);
                var darkAt = new DateTimeOffset(localDate.Date + fallbackDark, offset);
                return (lightAt, darkAt, solar);
            }

            var lightStart = solar.Sunrise.Value.AddMinutes(settings.SunriseOffsetMinutes);
            var darkStart = solar.Sunset.Value.AddMinutes(settings.SunsetOffsetMinutes);
            return (lightStart, darkStart, solar);
        }

        /// <summary>
        /// NOAA Solar Calculation for official sunrise and sunset (zenith = 90.833°).
        /// Handles polar day (midnight sun) and polar night without throwing or returning NaN.
        /// </summary>
        public static SolarWindow CalculateSolarWindow(
            DateTime localDate,
            TimeSpan utcOffset,
            double latitudeDegrees,
            double longitudeDegrees)
        {
            double lat = Math.Clamp(latitudeDegrees, -89.9, 89.9);
            double lon = Math.Clamp(longitudeDegrees, -180.0, 180.0);

            // Compute Julian Day at local noon (converted to UTC)
            var localNoonUtc = new DateTimeOffset(localDate.Year, localDate.Month, localDate.Day, 12, 0, 0, utcOffset).ToUniversalTime();
            double jd = ToJulianDay(localNoonUtc.UtcDateTime);
            double jc = (jd - 2451545.0) / 36525.0; // Julian Century

            // Geometric Mean Longitude & Anomaly of the Sun (degrees)
            double geomMeanLongSun = (280.46646 + jc * (36000.76983 + jc * 0.0003032)) % 360.0;
            if (geomMeanLongSun < 0) geomMeanLongSun += 360.0;
            double geomMeanAnomSun = 357.52911 + jc * (35999.05029 - 0.0001537 * jc);
            double eccentEarthOrbit = 0.016708634 - jc * (0.000042037 + 0.0000001267 * jc);

            double anomRad = DegToRad(geomMeanAnomSun);
            double sunEqOfCtr = Math.Sin(anomRad) * (1.914602 - jc * (0.004817 + 0.000014 * jc))
                                + Math.Sin(2 * anomRad) * (0.019993 - 0.000101 * jc)
                                + Math.Sin(3 * anomRad) * 0.000289;

            double sunTrueLong = geomMeanLongSun + sunEqOfCtr;
            double sunAppLong = sunTrueLong - 0.00569 - 0.00478 * Math.Sin(DegToRad(125.04 - 1934.136 * jc));

            double meanObliqEcliptic = 23.0 + (26.0 + ((21.448 - jc * (46.815 + jc * (0.00059 - jc * 0.001813))) / 60.0)) / 60.0;
            double obliqCorr = meanObliqEcliptic + 0.00256 * Math.Cos(DegToRad(125.04 - 1934.136 * jc));

            double sunDeclinRad = Math.Asin(Math.Sin(DegToRad(obliqCorr)) * Math.Sin(DegToRad(sunAppLong)));

            double y = Math.Tan(DegToRad(obliqCorr / 2.0));
            y *= y;

            double longRad = DegToRad(geomMeanLongSun);
            double eqOfTimeMinutes = 4.0 * RadToDeg(
                y * Math.Sin(2.0 * longRad)
                - 2.0 * eccentEarthOrbit * Math.Sin(anomRad)
                + 4.0 * eccentEarthOrbit * y * Math.Sin(anomRad) * Math.Cos(2.0 * longRad)
                - 0.5 * y * y * Math.Sin(4.0 * longRad)
                - 1.25 * eccentEarthOrbit * eccentEarthOrbit * Math.Sin(2.0 * anomRad));

            double latRad = DegToRad(lat);
            double cosHa = (Math.Cos(DegToRad(OfficialZenithDegrees)) / (Math.Cos(latRad) * Math.Cos(sunDeclinRad)))
                           - Math.Tan(latRad) * Math.Tan(sunDeclinRad);

            if (cosHa < -1.0)
            {
                // Sun never sets (polar day / midnight sun)
                return new SolarWindow(null, null, IsPolarDay: true, IsPolarNight: false);
            }

            if (cosHa > 1.0)
            {
                // Sun never rises (polar night)
                return new SolarWindow(null, null, IsPolarDay: false, IsPolarNight: true);
            }

            double haDegrees = RadToDeg(Math.Acos(cosHa));
            double tzHours = utcOffset.TotalHours;
            double solarNoonMinutes = 720.0 - 4.0 * lon - eqOfTimeMinutes + tzHours * 60.0;
            double sunriseMinutes = solarNoonMinutes - haDegrees * 4.0;
            double sunsetMinutes = solarNoonMinutes + haDegrees * 4.0;

            var dayStart = new DateTimeOffset(localDate.Year, localDate.Month, localDate.Day, 0, 0, 0, utcOffset);
            var sunrise = dayStart.AddMinutes(sunriseMinutes);
            var sunset = dayStart.AddMinutes(sunsetMinutes);

            return new SolarWindow(sunrise, sunset, IsPolarDay: false, IsPolarNight: false);
        }

        public static TimeSpan ParseTimeOfDay(string? text, TimeSpan fallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            if (TimeSpan.TryParseExact(text.Trim(), new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out var parsed)
                && parsed >= TimeSpan.Zero && parsed < TimeSpan.FromHours(24))
            {
                return parsed;
            }
            return fallback;
        }

        private static double ToJulianDay(DateTime utc)
        {
            // Unix epoch 1970-01-01T00:00:00Z is JD 2440587.5
            double unixSeconds = (utc - DateTime.UnixEpoch).TotalSeconds;
            return unixSeconds / 86400.0 + 2440587.5;
        }

        private static double DegToRad(double deg) => deg * Math.PI / 180.0;
        private static double RadToDeg(double rad) => rad * 180.0 / Math.PI;
    }
}
