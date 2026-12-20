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

            // Wait 7.5s for throughput to stabilize before surfacing an ETA value
            if (elapsed.TotalSeconds < 7.5)
                return null;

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
        /// Formats a duration using Windows-style progressive rounding so longer transfers never
        /// jitter with noisy seconds/minutes:
        /// &lt;5s -&gt; "&lt; 5s" | 5-15s -&gt; 5s | 15-60s -&gt; 10s | 1-10m -&gt; 1m | 10-60m -&gt; 5m |
        /// 1-3h -&gt; 15m | 3-8h -&gt; 30m | &gt;=8h -&gt; 1h.
        /// </summary>
        public static string FormatEta(TimeSpan? remaining, bool includePrefix = true)
        {
            if (!remaining.HasValue) return includePrefix ? "ETA --" : "--";
            double totalSec = Math.Max(0, remaining.Value.TotalSeconds);

            string core;
            if (totalSec < 5.0)
            {
                core = "< 5s";
            }
            else if (totalSec < 15.0)
            {
                int s = (int)(Math.Round(totalSec / 5.0) * 5);
                core = $"~{Math.Max(5, s)}s";
            }
            else if (totalSec < 55.0)
            {
                int s = (int)(Math.Round(totalSec / 10.0) * 10);
                core = $"~{s}s";
            }
            else if (totalSec < 600.0) // < 10 min -> nearest 1 min
            {
                int m = Math.Max(1, (int)Math.Round(totalSec / 60.0));
                core = $"~{m} min";
            }
            else if (totalSec < 3600.0) // 10 - 60 min -> nearest 5 min
            {
                int m = (int)(Math.Round((totalSec / 60.0) / 5.0) * 5);
                core = m >= 60 ? "~1h" : $"~{Math.Max(10, m)} min";
            }
            else if (totalSec < 10800.0) // 1 - 3 hours -> nearest 15 min
            {
                int roundedMin = (int)(Math.Round((totalSec / 60.0) / 15.0) * 15);
                int h = roundedMin / 60;
                int m = roundedMin % 60;
                core = m == 0 ? $"~{h}h" : $"~{h}h {m:D2}m";
            }
            else if (totalSec < 28800.0) // 3 - 8 hours -> nearest 30 min
            {
                int roundedMin = (int)(Math.Round((totalSec / 60.0) / 30.0) * 30);
                int h = roundedMin / 60;
                int m = roundedMin % 60;
                core = m == 0 ? $"~{h}h" : $"~{h}h {m:D2}m";
            }
            else // >= 8 hours -> nearest 1 hour
            {
                int h = Math.Max(8, (int)Math.Round(totalSec / 3600.0));
                core = $"~{h}h";
            }

            return includePrefix ? $"ETA {core}" : core;
        }
    }
}
