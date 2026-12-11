using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.MHL;

namespace FilmrauschDITSuite.IO
{
    public class JobProgress
    {
        public int TotalFiles { get; init; }
        public int FilesCompleted { get; init; }
        public long TotalBytes { get; init; }
        public long BytesCompleted { get; init; }
        public double Percentage { get; init; }
        public double SpeedMegabytesPerSecond { get; init; }
        public TimeSpan? EstimatedRemaining { get; init; }
        public string CurrentAction { get; init; } = "Copying:";
        public string CurrentFileName { get; init; } = string.Empty;

        public string FormattedData =>
            $"{FormatBytes(BytesCompleted)} / {FormatBytes(TotalBytes)} ({FilesCompleted}/{TotalFiles} files)";

        public string FormattedSpeedAndEta
        {
            get
            {
                string speedText = SpeedMegabytesPerSecond >= 1000
                    ? $"{SpeedMegabytesPerSecond / 1024.0:F2} GB/s"
                    : $"{SpeedMegabytesPerSecond:F0} MB/s";

                if (EstimatedRemaining is { TotalSeconds: >= 1 } eta && eta.TotalHours < 99)
                {
                    string etaText = eta.TotalHours >= 1
                        ? $"{(int)eta.TotalHours:D2}:{eta.Minutes:D2}:{eta.Seconds:D2}"
                        : $"{eta.Minutes:D2}:{eta.Seconds:D2}";
                    return $"{speedText} • ETA {etaText}";
                }

                return speedText;
            }
        }

        public static string FormatBytes(long bytes)
        {
            const double KB = 1024.0;
            const double MB = KB * 1024.0;
            const double GB = MB * 1024.0;
            const double TB = GB * 1024.0;

            if (bytes >= TB) return $"{bytes / TB:F2} TB";
            if (bytes >= GB) return $"{bytes / GB:F2} GB";
            if (bytes >= MB) return $"{bytes / MB:F1} MB";
            if (bytes >= KB) return $"{bytes / KB:F0} KB";
            return $"{bytes} B";
        }
    }

    public class MasterSyncController
    {
        private readonly DifferentialScanner _scanner = new();
        private readonly TransferEngine _transferEngine = new();
        private readonly AscMhlGenerator _mhlGenerator = new();
        private readonly StateManager _stateManager = new();

        public static VerificationMode ParseVerificationMode(string? modeText)
        {
            if (string.IsNullOrWhiteSpace(modeText)) return VerificationMode.None;
            if (modeText.Contains("xxHash3-128", StringComparison.OrdinalIgnoreCase) ||
                modeText.Contains("xxh128", StringComparison.OrdinalIgnoreCase))
                return VerificationMode.XxHash3_128;
            if (modeText.Contains("xxHash3", StringComparison.OrdinalIgnoreCase) ||
                modeText.Contains("xxh3", StringComparison.OrdinalIgnoreCase))
                return VerificationMode.XxHash3_64;
            if (modeText.Contains("xxHash", StringComparison.OrdinalIgnoreCase) ||
                modeText.Contains("xxh64", StringComparison.OrdinalIgnoreCase))
                return VerificationMode.XxHash64;
            if (modeText.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) ||
                modeText.Contains("SHA256", StringComparison.OrdinalIgnoreCase))
                return VerificationMode.SHA256;
            if (modeText.Contains("SHA1", StringComparison.OrdinalIgnoreCase) ||
                modeText.Contains("SHA-1", StringComparison.OrdinalIgnoreCase))
                return VerificationMode.SHA1;
            if (modeText.Contains("MD5", StringComparison.OrdinalIgnoreCase))
                return VerificationMode.MD5;
            return VerificationMode.None;
        }

        public async Task<bool> ExecuteJobAsync(
            SyncJob job,
            IProgress<JobProgress>? progress = null,
            CancellationToken cancellationToken = default,
            AsyncPauseGate? pauseGate = null)
        {
            var mhlEntries = new List<MhlEntry>();
            var activeStopwatch = new Stopwatch();

            void OnPauseStateChanged(bool isPaused)
            {
                if (isPaused) activeStopwatch.Stop();
                else activeStopwatch.Start();
            }

            if (pauseGate != null)
            {
                pauseGate.PauseStateChanged += OnPauseStateChanged;
            }

            try
            {
                if (IsVolumeOffline(job.SideA) || IsVolumeOffline(job.SideB))
                {
                    job.Status = SyncJobStatus.Hardware_Wait;
                    return false;
                }

                if (ArePathsOverlapping(job.SideA, job.SideB))
                {
                    throw new InvalidOperationException("Source and Destination folders cannot be identical or nested inside one another.");
                }

                string normalizedDestRoot = EnsureTrailingSeparator(Path.GetFullPath(job.SideB));

                // 1. Build ScannerOptions from persisted AppSettings + per-job settings
                var appSettings = _stateManager.LoadSettings();
                var scannerOptions = new ScannerOptions
                {
                    HeavyExtensions = ScannerOptions.ParseCsvList(appSettings.HeavyExts),
                    IgnorePatterns = ScannerOptions.ParseCsvList(appSettings.GlobalIgnores, job.Ignore),
                    ProxyMode = string.IsNullOrWhiteSpace(job.ProxyMode) ? "Standard (Sync Everything)" : job.ProxyMode
                };

                var stateA = _scanner.ScanDirectory(job.SideA, scannerOptions);
                var stateB = _scanner.ScanDirectory(job.SideB, scannerOptions);
                var queue = _scanner.CalculateSyncQueue(stateA, stateB);

                var copyTasks = queue.FindAll(t => t.Action == SyncActionType.CopyAToB);
                var fileTasks = copyTasks.Where(t => !t.IsDirectory).ToList();

                int totalFiles = fileTasks.Count;
                long totalFileBytes = fileTasks.Sum(t => stateA.TryGetValue(t.RelativePath, out var fs) ? fs.Size : 0L);

                VerificationMode vMode = ParseVerificationMode(job.VerificationMode);
                long totalIoWorkBytes = vMode == VerificationMode.None ? totalFileBytes : totalFileBytes * 2;

                int maxRetries = job.HashRetries > 0
                    ? job.HashRetries
                    : (int.TryParse(appSettings.HashRetries, out int parsedRetries) && parsedRetries > 0 ? parsedRetries : 3);

                // Nothing to sync -> complete immediately
                if (copyTasks.Count == 0)
                {
                    progress?.Report(new JobProgress
                    {
                        TotalFiles = 0,
                        FilesCompleted = 0,
                        TotalBytes = 0,
                        BytesCompleted = 0,
                        Percentage = 100,
                        CurrentAction = "Up to date",
                        CurrentFileName = string.Empty
                    });
                    job.Status = SyncJobStatus.Completed;
                    return true;
                }

                if (pauseGate == null || !pauseGate.IsPaused)
                {
                    activeStopwatch.Start();
                }

                int filesCompleted = 0;
                long completedFileBytes = 0;
                long completedIoWorkBytes = 0;
                long lastUiReportTick = 0;

                void ReportSnapshot(long inFlightCopyBytes, long inFlightIoBytes, string action, string fileName, bool force = false)
                {
                    if (progress == null) return;

                    long nowTick = Environment.TickCount64;
                    if (!force && nowTick - lastUiReportTick < 50) return;
                    lastUiReportTick = nowTick;

                    long currentBytesDone = Math.Min(totalFileBytes, completedFileBytes + inFlightCopyBytes);
                    long currentIoDone = Math.Min(totalIoWorkBytes, completedIoWorkBytes + inFlightIoBytes);

                    double pct = totalIoWorkBytes > 0
                        ? (double)currentIoDone / totalIoWorkBytes * 100.0
                        : (totalFiles > 0 ? (double)filesCompleted / totalFiles * 100.0 : 100.0);

                    double elapsedSec = activeStopwatch.Elapsed.TotalSeconds;
                    double speedMBps = elapsedSec > 0.05
                        ? (currentIoDone / (1024.0 * 1024.0)) / elapsedSec
                        : 0.0;

                    TimeSpan? eta = null;
                    if (speedMBps > 0.1 && currentIoDone < totalIoWorkBytes)
                    {
                        double remainingMB = (totalIoWorkBytes - currentIoDone) / (1024.0 * 1024.0);
                        eta = TimeSpan.FromSeconds(remainingMB / speedMBps);
                    }

                    progress.Report(new JobProgress
                    {
                        TotalFiles = totalFiles,
                        FilesCompleted = filesCompleted,
                        TotalBytes = totalFileBytes,
                        BytesCompleted = currentBytesDone,
                        Percentage = Math.Clamp(pct, 0, 100),
                        SpeedMegabytesPerSecond = speedMBps,
                        EstimatedRemaining = eta,
                        CurrentAction = action,
                        CurrentFileName = fileName
                    });
                }

                // 2. Process Directories & Files
                foreach (var task in copyTasks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pauseGate != null)
                    {
                        await pauseGate.WaitWhilePausedAsync(cancellationToken);
                    }

                    string sourcePath = Path.GetFullPath(Path.Combine(job.SideA, task.RelativePath));
                    string destPath = Path.GetFullPath(Path.Combine(job.SideB, task.RelativePath));

                    if (!destPath.StartsWith(normalizedDestRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException($"Blocked destination path traversal: {task.RelativePath}");
                    }

                    if (task.IsDirectory)
                    {
                        Directory.CreateDirectory(destPath);
                        continue;
                    }

                    string fileName = Path.GetFileName(sourcePath);
                    ReportSnapshot(0, 0, "Copying:", fileName, force: true);

                    TransferResult? transferResult = null;

                    for (int attempt = 1; attempt <= maxRetries; attempt++)
                    {
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

                            var chunkProgress = new SyncProgress<TransferTelemetry>(telemetry =>
                            {
                                if (telemetry.Stage == TransferStage.Copying)
                                {
                                    ReportSnapshot(
                                        inFlightCopyBytes: telemetry.BytesProcessed,
                                        inFlightIoBytes: telemetry.BytesProcessed,
                                        action: attempt > 1 ? $"Retry {attempt}/{maxRetries} Copying:" : "Copying:",
                                        fileName: fileName);
                                }
                                else
                                {
                                    ReportSnapshot(
                                        inFlightCopyBytes: telemetry.TotalBytes,
                                        inFlightIoBytes: telemetry.TotalBytes + telemetry.BytesProcessed,
                                        action: "Verifying:",
                                        fileName: fileName);
                                }
                            });

                            transferResult = await _transferEngine.CopyAndVerifyAsync(
                                sourcePath,
                                destPath,
                                vMode,
                                chunkProgress,
                                cancellationToken,
                                pauseGate);

                            break;
                        }
                        catch (IOException ex) when (ex.Message.Contains("HASH_MISMATCH", StringComparison.Ordinal))
                        {
                            Console.WriteLine($"[Warning] Hash mismatch on {fileName}. Attempt {attempt} of {maxRetries}...");
                            if (attempt == maxRetries) throw;
                        }
                    }

                    if (transferResult != null)
                    {
                        filesCompleted++;
                        completedFileBytes += transferResult.BytesTransferred;
                        completedIoWorkBytes += vMode == VerificationMode.None
                            ? transferResult.BytesTransferred
                            : transferResult.BytesTransferred * 2;

                        if (vMode != VerificationMode.None && !string.IsNullOrEmpty(transferResult.HashHex))
                        {
                            var destInfo = new FileInfo(destPath);
                            mhlEntries.Add(new MhlEntry
                            {
                                RelativePath = task.RelativePath,
                                Size = destInfo.Length,
                                HashAlgorithm = transferResult.MhlHashFormat,
                                HashString = transferResult.HashHex,
                                LastModifiedUtc = destInfo.LastWriteTimeUtc.ToString("O"),
                                CreationDateUtc = destInfo.CreationTimeUtc.ToString("O")
                            });
                        }

                        ReportSnapshot(0, 0, "Copying:", fileName, force: true);
                    }
                }

                // 3. Generate ASC-MHL v2.0 Cryptographic Receipt with REAL digests
                if (mhlEntries.Count > 0)
                {
                    ReportSnapshot(0, 0, "Writing MHL:", "ascmhl_chain.xml", force: true);
                    _mhlGenerator.GenerateReceipt(job.SideB, mhlEntries, job.Name);
                }

                job.Status = SyncJobStatus.Completed;
                return true;
            }
            catch (OperationCanceledException)
            {
                job.Status = SyncJobStatus.Cancelled;
                return false;
            }
            catch (Exception ex)
            {
                if (IsVolumeOffline(job.SideA) || IsVolumeOffline(job.SideB))
                {
                    Console.WriteLine($"[Hardware Wait] Drive disconnected during '{job.Name}'. Parking job until drive reconnects.");
                    job.Status = SyncJobStatus.Hardware_Wait;
                    return false;
                }

                Console.WriteLine($"[Error] Job {job.Name} failed: {ex.Message}");
                job.Status = SyncJobStatus.Failed;
                return false;
            }
            finally
            {
                activeStopwatch.Stop();
                if (pauseGate != null)
                {
                    pauseGate.PauseStateChanged -= OnPauseStateChanged;
                }
            }
        }

        public static bool ArePathsOverlapping(string pathA, string pathB)
        {
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
                return false;

            string fullA = EnsureTrailingSeparator(Path.GetFullPath(pathA));
            string fullB = EnsureTrailingSeparator(Path.GetFullPath(pathB));

            return fullA.StartsWith(fullB, StringComparison.OrdinalIgnoreCase) ||
                   fullB.StartsWith(fullA, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsVolumeOffline(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(path));
                return string.IsNullOrWhiteSpace(root) || !Directory.Exists(root);
            }
            catch
            {
                return true;
            }
        }

        private static string EnsureTrailingSeparator(string fullPath)
            => fullPath.EndsWith(Path.DirectorySeparatorChar)
                ? fullPath
                : fullPath + Path.DirectorySeparatorChar;

        /// <summary>
        /// Synchronous IProgress implementation that invokes callbacks directly on the I/O worker
        /// so MasterSyncController's 50ms throttle runs before posting to the UI thread.
        /// </summary>
        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> _handler;
            public SyncProgress(Action<T> handler) => _handler = handler;
            public void Report(T value) => _handler(value);
        }
    }
}
