using System;

namespace FilmrauschDITSuite.Core.Engine
{
    /// <summary>
    /// Smoothed Exponentially-Weighted Moving Average (EWMA) ETA estimator for transfers,
    /// syncs, proxy transcodes, cloud uploads, and cryptographic verifications.
    /// Avoids wild ETA jitter during small-file bursts or OS write-cache flushes.
    /// </summary>
    public sealed class EtaEstimator
    {
        private readonly double _alpha;
        private double _smoothedRatePerSec;
        private bool _hasSample;

        public EtaEstimator(double alpha = 0.25)
        {
            _alpha = Math.Clamp(alpha, 0.05, 0.9);
        }

        public void Reset()
        {
            _smoothedRatePerSec = 0;
            _hasSample = false;
        }

        /// <summary>
        /// Updates the smoothed rate (e.g. bytes/sec or percent/sec) and returns the estimated
        /// remaining duration, or null if not enough progress has been observed yet.
        /// </summary>
        public TimeSpan? UpdateAndEstimate(double completedUnits, double totalUnits, TimeSpan elapsed)
        {
            if (totalUnits <= 0 || completedUnits <= 0 || elapsed.TotalSeconds < 0.25)
                return null;

            double remaining = Math.Max(0, totalUnits - completedUnits);
            if (remaining <= 0.0001) return TimeSpan.Zero;

            double instantRate = completedUnits / elapsed.TotalSeconds;
            if (instantRate <= 0 || double.IsNaN(instantRate) || double.IsInfinity(instantRate))
                return null;

            _smoothedRatePerSec = _hasSample
                ? (_alpha * instantRate) + ((1.0 - _alpha) * _smoothedRatePerSec)
                : instantRate;
            _hasSample = true;

            if (_smoothedRatePerSec <= 1e-9) return null;
            double secondsLeft = remaining / _smoothedRatePerSec;
            if (double.IsNaN(secondsLeft) || double.IsInfinity(secondsLeft) || secondsLeft > 86400 * 7)
                return null;

            return TimeSpan.FromSeconds(Math.Max(0, secondsLeft));
        }

        /// <summary>
        /// Stateless helper for estimating remaining time directly from known remaining units and current rate.
        /// </summary>
        public static TimeSpan? EstimateFromRate(double remainingUnits, double ratePerSec)
        {
            if (remainingUnits <= 0) return TimeSpan.Zero;
            if (ratePerSec <= 1e-9 || double.IsNaN(ratePerSec) || double.IsInfinity(ratePerSec)) return null;
            double seconds = remainingUnits / ratePerSec;
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds > 86400 * 7) return null;
            return TimeSpan.FromSeconds(Math.Max(0, seconds));
        }

        /// <summary>
        /// Formats a duration cleanly for DIT HUD badges (e.g. "ETA 12s", "ETA 4m 18s", "ETA 1h 05m").
        /// </summary>
        public static string FormatEta(TimeSpan? remaining, bool includePrefix = true)
        {
            if (!remaining.HasValue) return includePrefix ? "ETA --" : "--";
            var ts = remaining.Value;
            if (ts.TotalSeconds < 1) return includePrefix ? "ETA <1s" : "<1s";

            string core;
            if (ts.TotalHours >= 1)
                core = $"{(int)ts.TotalHours}h {ts.Minutes:D2}m";
            else if (ts.TotalMinutes >= 1)
                core = $"{ts.Minutes}m {ts.Seconds:D2}s";
            else
                core = $"{Math.Max(1, (int)Math.Ceiling(ts.TotalSeconds))}s";

            return includePrefix ? $"ETA {core}" : core;
        }
    }
}
