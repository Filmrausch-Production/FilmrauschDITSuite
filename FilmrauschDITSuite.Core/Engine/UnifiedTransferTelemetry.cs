using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmrauschDITSuite.Core.Engine
{
    public sealed record JobTelemetrySnapshot(
        string JobId,
        string Name,
        string Phase,
        long BytesDone,
        long TotalBytes,
        double SpeedMBps,
        bool IsPaused,
        bool IsScanning,
        int FilesDone,
        int TotalFiles)
    {
        public double Percentage => TotalBytes > 0
            ? Math.Clamp((double)BytesDone / TotalBytes * 100.0, 0.0, 100.0)
            : 0.0;
    }

    public sealed record CombinedTelemetryResult(
        int RunningCount,
        int PausedCount,
        int ScanningCount,
        long TotalBytesDone,
        long TotalBytesWork,
        double CombinedPercentage,
        double CombinedSpeedMBps,
        TimeSpan? Remaining,
        string EtaLabel,
        string FinishClockTooltip,
        string BytesSummaryLabel,
        string StatusHintLabel);

    /// <summary>
    /// Single-source-of-truth monotonic ETA tracker for one scope (either one job or the combined dock).
    /// - Shows "calculating" during warm-up (first seconds / zero rate).
    /// - Smooths throughput via EWMA and rate-limits display updates to at most once per second.
    /// - Clamps sudden spikes/drops so ETA decreases smoothly without jarring jumps.
    /// </summary>
    public sealed class MonotonicEtaTracker
    {
        private readonly double _alpha;
        private readonly double _maxStepFraction;
        private double _smoothedRateBytesPerSec;
        private bool _hasRate;
        private TimeSpan? _lastEmittedEta;
        private DateTimeOffset _lastEmitTime = DateTimeOffset.MinValue;
        private DateTimeOffset _startedAt = DateTimeOffset.MinValue;

        public MonotonicEtaTracker(double alpha = 0.15, double maxStepFraction = 0.12)
        {
            _alpha = Math.Clamp(alpha, 0.05, 0.5);
            _maxStepFraction = Math.Clamp(maxStepFraction, 0.02, 0.5);
        }

        public void Reset()
        {
            _smoothedRateBytesPerSec = 0;
            _hasRate = false;
            _lastEmittedEta = null;
            _lastEmitTime = DateTimeOffset.MinValue;
            _startedAt = DateTimeOffset.MinValue;
        }

        public (TimeSpan? Eta, string Label, string FinishClockTooltip) Update(
            long remainingBytes,
            double instantRateBytesPerSec,
            bool isPaused,
            bool isScanning,
            DateTimeOffset nowUtc)
        {
            if (isPaused)
                return (null, "paused", "Paused — resume to continue");

            if (isScanning)
                return (null, "scanning", "Scanning source files...");

            if (remainingBytes <= 0)
            {
                _lastEmittedEta = TimeSpan.Zero;
                return (TimeSpan.Zero, "almost done", "Finishing up");
            }

            if (_startedAt == DateTimeOffset.MinValue)
                _startedAt = nowUtc;

            if (instantRateBytesPerSec > 1.0 && !double.IsNaN(instantRateBytesPerSec) && !double.IsInfinity(instantRateBytesPerSec))
            {
                _smoothedRateBytesPerSec = _hasRate
                    ? (_alpha * instantRateBytesPerSec) + ((1.0 - _alpha) * _smoothedRateBytesPerSec)
                    : instantRateBytesPerSec;
                _hasRate = true;
            }

            // Warm-up: require >= 1.5s elapsed and a valid rate before displaying a numeric ETA
            if (!_hasRate || _smoothedRateBytesPerSec <= 1.0 || (nowUtc - _startedAt).TotalSeconds < 1.5)
            {
                return (null, "calculating", "Calculating remaining time...");
            }

            double rawSeconds = remainingBytes / _smoothedRateBytesPerSec;
            if (double.IsNaN(rawSeconds) || double.IsInfinity(rawSeconds) || rawSeconds > 86400 * 7)
                return (null, "calculating", "Calculating remaining time...");

            // Rate-limit to at most 1 update per second once an ETA has been emitted
            if (_lastEmittedEta.HasValue && (nowUtc - _lastEmitTime).TotalMilliseconds < 1000.0)
            {
                var cached = _lastEmittedEta.Value;
                return (cached, FormatReadableRemaining(cached), FormatFinishClock(nowUtc, cached));
            }

            double finalSeconds = rawSeconds;
            if (_lastEmittedEta.HasValue)
            {
                double prev = _lastEmittedEta.Value.TotalSeconds;
                double maxDelta = Math.Max(5.0, prev * _maxStepFraction);
                if (finalSeconds > prev + maxDelta) finalSeconds = prev + maxDelta;
                else if (finalSeconds < prev - maxDelta) finalSeconds = Math.Max(0, prev - maxDelta);
            }

            var eta = TimeSpan.FromSeconds(Math.Max(0, finalSeconds));
            _lastEmittedEta = eta;
            _lastEmitTime = nowUtc;
            return (eta, FormatReadableRemaining(eta), FormatFinishClock(nowUtc, eta));
        }

        public static string FormatReadableRemaining(TimeSpan remaining)
        {
            double sec = Math.Max(0, remaining.TotalSeconds);
            if (sec < 10) return "less than 10s left";
            if (sec < 55)
            {
                int rounded = Math.Max(10, (int)(Math.Round(sec / 10.0) * 10));
                return $"about {rounded}s left";
            }
            if (sec < 3600) // 1 - 59 min
            {
                int min = Math.Max(1, (int)Math.Round(sec / 60.0));
                return min >= 60 ? "about 1 h left" : $"about {min} min left";
            }
            if (sec < 7200) // 1 - 2 hours -> round to 5 min
            {
                int totalMin = (int)(Math.Round((sec / 60.0) / 5.0) * 5);
                int h = totalMin / 60;
                int m = totalMin % 60;
                return m == 0 ? $"about {h} h left" : $"about {h} h {m} min left";
            }
            // >= 2 hours -> round to 10 min
            int roundedMin = (int)(Math.Round((sec / 60.0) / 10.0) * 10);
            int hrs = roundedMin / 60;
            int mins = roundedMin % 60;
            return mins == 0 ? $"about {hrs} h left" : $"about {hrs} h {mins} min left";
        }

        public static string FormatFinishClock(DateTimeOffset nowUtc, TimeSpan remaining)
        {
            var finishLocal = nowUtc.ToLocalTime().Add(remaining);
            return $"done around {finishLocal:HH:mm}";
        }
    }

    /// <summary>
    /// Computes the byte-weighted combined progress across all running jobs (Section 7):
    /// Percentage = sum(BytesDone) / sum(TotalBytes).
    /// Paused jobs keep their remaining bytes in the total but contribute 0 speed.
    /// Scanning jobs (TotalBytes == 0) do not jump the percentage and show a "scanning" hint.
    /// </summary>
    public static class CombinedProgressCalculator
    {
        public static CombinedTelemetryResult Compute(
            IReadOnlyList<JobTelemetrySnapshot> runningJobs,
            MonotonicEtaTracker combinedTracker,
            DateTimeOffset nowUtc,
            string? singleJobEtaLabelOverride = null,
            string? singleJobClockTooltipOverride = null)
        {
            if (runningJobs == null || runningJobs.Count == 0)
            {
                combinedTracker.Reset();
                return new CombinedTelemetryResult(
                    0, 0, 0, 0, 0, 0, 0, null, string.Empty, string.Empty, string.Empty, string.Empty);
            }

            int pausedCount = runningJobs.Count(j => j.IsPaused);
            int scanningCount = runningJobs.Count(j => j.IsScanning || j.TotalBytes <= 0);
            var sizedJobs = runningJobs.Where(j => !j.IsScanning && j.TotalBytes > 0).ToList();

            long totalDone = sizedJobs.Sum(j => Math.Clamp(j.BytesDone, 0L, j.TotalBytes));
            long totalWork = sizedJobs.Sum(j => j.TotalBytes);
            double pct = totalWork > 0 ? Math.Clamp((double)totalDone / totalWork * 100.0, 0.0, 100.0) : 0.0;

            double combinedSpeedMBps = runningJobs
                .Where(j => !j.IsPaused && !j.IsScanning)
                .Sum(j => Math.Max(0.0, j.SpeedMBps));

            long remainingBytes = Math.Max(0L, totalWork - totalDone);
            bool allPaused = pausedCount == runningJobs.Count;
            bool allScanning = sizedJobs.Count == 0;

            TimeSpan? eta;
            string etaLabel;
            string clockTooltip;

            // Section 7 rule: With exactly 1 running job, dock ETA MUST equal that job's ETA!
            if (runningJobs.Count == 1 && !string.IsNullOrWhiteSpace(singleJobEtaLabelOverride))
            {
                etaLabel = singleJobEtaLabelOverride!;
                clockTooltip = singleJobClockTooltipOverride ?? string.Empty;
                eta = combinedSpeedMBps > 0.01 ? TimeSpan.FromSeconds(remainingBytes / (combinedSpeedMBps * 1048576.0)) : null;
            }
            else
            {
                (eta, etaLabel, clockTooltip) = combinedTracker.Update(
                    remainingBytes,
                    combinedSpeedMBps * 1048576.0,
                    allPaused,
                    allScanning,
                    nowUtc);
            }

            var hints = new List<string>();
            if (pausedCount > 0) hints.Add($"{pausedCount} paused");
            if (scanningCount > 0) hints.Add($"{scanningCount} scanning");

            string bytesSummary = totalWork > 0
                ? $"{FormatBytes(totalDone)} of {FormatBytes(totalWork)}"
                : "Scanning files...";

            return new CombinedTelemetryResult(
                runningJobs.Count,
                pausedCount,
                scanningCount,
                totalDone,
                totalWork,
                pct,
                combinedSpeedMBps,
                eta,
                etaLabel,
                clockTooltip,
                bytesSummary,
                string.Join(" · ", hints));
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:0.#} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:0.#} MB";
            double gb = mb / 1024.0;
            if (gb < 1024) return $"{gb:0.##} GB";
            return $"{gb / 1024.0:0.##} TB";
        }
    }
}
