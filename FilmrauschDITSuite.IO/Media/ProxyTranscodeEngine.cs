using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO.Media
{
    /// <summary>
    /// Built-in Blackmagic Proxy Generator–style background transcoding engine.
    /// Supports native ffmpeg (ProRes, Sony XAVC, Canon, Panasonic, DJI, MP4/MXF) with GPU auto-detect
    /// (NVENC / QSV / AMF -> CPU fallback), optional .cube LUT & timecode burn-in, upfront Output Location
    /// modes (Beside Originals \Proxy\ OR Dedicated Mirrored Proxy Root without touching originals),
    /// Active-Write safety, and Extract/Delete Proxy utilities.
    /// </summary>
    public sealed class ProxyTranscodeEngine : IDisposable
    {
        private static readonly HashSet<string> NativeFfmpegExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mov", ".mp4", ".mxf", ".m4v", ".mkv", ".avi", ".mts", ".m2ts", ".mpg", ".mpeg", ".ts", ".crm"
        };

        private static readonly HashSet<string> RawCameraExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".braw", ".r3d", ".ari", ".arx"
        };

        private static readonly Regex StrictSmpteTimecodeRegex = new(@"^\d{2}[:;]\d{2}[:;]\d{2}[:;]\d{2}$", RegexOptions.Compiled);

        private readonly MediaProbeService _probeService;
        private readonly Channel<ProxyJobItem> _queue = Channel.CreateUnbounded<ProxyJobItem>();
        private readonly ConcurrentDictionary<string, ProxyJobItem> _activeJobs = new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _engineCts = new();
        private readonly Task _workerTask;

        private CancellationTokenSource? _activeJobCts;
        private volatile bool _isPaused = true; // Paused by default so DIT offloads stay at full I/O & CPU/GPU speed
        private volatile bool _isProcessingJob;
        private ProxyDecoderCapabilities? _cachedCapabilities;

        public event Action<ProxyJobItem>? JobEnqueued;
        public event Action<ProxyJobItem>? JobStarted;
        public event Action<ProxyJobItem>? JobCompleted;
        public event Action<string>? LogMessage;

        public bool IsPaused => _isPaused;
        public bool IsBusy => _isProcessingJob || (!_isPaused && !_activeJobs.IsEmpty);

        /// <summary>
        /// Returns true if any currently active (or queued while unpaused) proxy transcode job
        /// reads from or writes to the given drive root (including AdditionalMirrorOutputPaths).
        /// Used by Hardware Bay to lock affected drives against accidental Eject or Fake-Format!
        /// </summary>
        public bool IsDriveRootInUse(string? driveRoot)
        {
            if (string.IsNullOrWhiteSpace(driveRoot)) return false;
            string norm = driveRoot.TrimEnd('\\') + "\\";

            foreach (var job in _activeJobs.Values)
            {
                if (_isPaused && job.Status != ProxyJobStatus.Transcoding) continue;
                if (PathStartsWithRoot(job.SourcePath, norm) ||
                    PathStartsWithRoot(job.OutputPath, norm) ||
                    job.AdditionalMirrorOutputPaths.Any(m => PathStartsWithRoot(m, norm)))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool PathStartsWithRoot(string? path, string normRoot)
            => !string.IsNullOrWhiteSpace(path) && path.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase);

        public ProxyTranscodeEngine(MediaProbeService? probeService = null)
        {
            _probeService = probeService ?? new MediaProbeService();
            _workerTask = Task.Run(() => WorkerLoopAsync(_engineCts.Token));
        }

        /// <summary>
        /// Restores previously persisted Queued jobs into the proxy engine on app startup (remains paused until user resumes).
        /// </summary>
        public List<ProxyJobItem> RestorePersistedJobs(IEnumerable<ProxyJobItem> savedJobs)
        {
            var restored = new List<ProxyJobItem>();
            if (savedJobs == null) return restored;

            foreach (var job in savedJobs)
            {
                if (job == null || string.IsNullOrWhiteSpace(job.SourcePath) || !File.Exists(job.SourcePath))
                    continue;
                if (job.Status is not (ProxyJobStatus.Queued or ProxyJobStatus.Transcoding))
                    continue;
                if (IsProxyUpToDate(job.SourcePath, job.OutputPath) &&
                    job.AdditionalMirrorOutputPaths.All(m => IsProxyUpToDate(job.SourcePath, m)))
                    continue;

                job.Status = ProxyJobStatus.Queued;
                job.ProgressPercent = 0;
                job.StatusDetail = _isPaused ? "Queued (Paused)" : "Queued";
                if (_activeJobs.TryAdd(job.SourcePath, job))
                {
                    _queue.Writer.TryWrite(job);
                    restored.Add(job);
                }
            }
            return restored;
        }

        public static bool ArePathsOverlapping(string? pathA, string? pathB)
        {
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB)) return false;
            try
            {
                string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathA));
                string b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathB));
                if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
                string aSep = a.EndsWith(Path.DirectorySeparatorChar) ? a : a + Path.DirectorySeparatorChar;
                string bSep = b.EndsWith(Path.DirectorySeparatorChar) ? b : b + Path.DirectorySeparatorChar;
                return a.StartsWith(bSep, StringComparison.OrdinalIgnoreCase) ||
                       b.StartsWith(aSep, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsSupportedVideoFile(string filePath)
        {
            string ext = Path.GetExtension(filePath);
            return NativeFfmpegExtensions.Contains(ext) || RawCameraExtensions.Contains(ext);
        }

        public ProxyDecoderCapabilities DetectCapabilities(bool forceRefresh = false)
        {
            if (_cachedCapabilities != null && !forceRefresh)
                return _cachedCapabilities;

            string ffmpeg = LocateExecutable("ffmpeg.exe", "ffmpeg") ?? string.Empty;
            bool hasFfmpeg = !string.IsNullOrEmpty(ffmpeg);

            string h264Gpu = string.Empty;
            string hevcGpu = string.Empty;
            string gpuSummary = hasFfmpeg ? "CPU (libx264)" : "ffmpeg not found";

            if (hasFfmpeg)
            {
                string encoders = QueryFfmpegEncoders(ffmpeg);
                if (encoders.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase))
                {
                    h264Gpu = "h264_nvenc";
                    hevcGpu = encoders.Contains("hevc_nvenc", StringComparison.OrdinalIgnoreCase) ? "hevc_nvenc" : string.Empty;
                    gpuSummary = "NVIDIA NVENC (GPU)";
                }
                else if (encoders.Contains("h264_qsv", StringComparison.OrdinalIgnoreCase))
                {
                    h264Gpu = "h264_qsv";
                    hevcGpu = encoders.Contains("hevc_qsv", StringComparison.OrdinalIgnoreCase) ? "hevc_qsv" : string.Empty;
                    gpuSummary = "Intel QuickSync (GPU)";
                }
                else if (encoders.Contains("h264_amf", StringComparison.OrdinalIgnoreCase))
                {
                    h264Gpu = "h264_amf";
                    hevcGpu = encoders.Contains("hevc_amf", StringComparison.OrdinalIgnoreCase) ? "hevc_amf" : string.Empty;
                    gpuSummary = "AMD AMF (GPU)";
                }
            }

            string brawDll = LocateBlackmagicRawDll() ?? string.Empty;
            string artCmd = LocateExecutable("art-cmd.exe", "art-cmd") ?? string.Empty;
            string redline = LocateExecutable("REDline.exe", "REDline") ?? string.Empty;

            _cachedCapabilities = new ProxyDecoderCapabilities
            {
                HasFfmpeg = hasFfmpeg,
                FfmpegPath = ffmpeg,
                PreferredH264GpuEncoder = h264Gpu,
                PreferredHevcGpuEncoder = hevcGpu,
                GpuSummary = gpuSummary,
                HasBrawDll = !string.IsNullOrEmpty(brawDll),
                BrawDllPath = brawDll,
                HasArriArtCmd = !string.IsNullOrEmpty(artCmd),
                ArriArtCmdPath = artCmd,
                HasRedline = !string.IsNullOrEmpty(redline),
                RedlinePath = redline
            };
            return _cachedCapabilities;
        }

        public void SetPaused(bool paused) => _isPaused = paused;

        public void CancelCurrentJob()
        {
            try { _activeJobCts?.Cancel(); } catch { }
        }

        /// <summary>
        /// Cancels the currently running transcode (cleaning up temp files in its finally block)
        /// AND drains/cancels every queued clip waiting in the proxy queue at once.
        /// </summary>
        public int CancelAllJobs()
        {
            int cancelledCount = 0;

            // 1. Drain all waiting jobs from the channel first so the worker won't start another clip
            while (_queue.Reader.TryRead(out var queuedJob))
            {
                queuedJob.Status = ProxyJobStatus.Cancelled;
                queuedJob.StatusDetail = "Cancelled (queue cleared)";
                _activeJobs.TryRemove(queuedJob.SourcePath, out _);
                cancelledCount++;
                JobCompleted?.Invoke(queuedJob);
            }

            // 2. Abort the active transcode (if any)
            try
            {
                if (_activeJobCts != null && !_activeJobCts.IsCancellationRequested)
                {
                    _activeJobCts.Cancel();
                    cancelledCount++;
                }
            }
            catch { }

            return cancelledCount;
        }

        /// <summary>
        /// Scans a watch folder (recursively, skipping \Proxy\ and hidden system/undo folders) and enqueues
        /// any new or updated video clips that are not actively being written.
        /// </summary>
        public List<ProxyJobItem> ScanAndEnqueueWatchFolder(ProxyWatchFolder folder)
        {
            var enqueued = new List<ProxyJobItem>();
            if (folder == null || string.IsNullOrWhiteSpace(folder.SourceFolderPath) || !Directory.Exists(folder.SourceFolderPath))
                return enqueued;

            string sourceRoot = Path.GetFullPath(folder.SourceFolderPath);
            string? customRoot = folder.OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored &&
                                 !string.IsNullOrWhiteSpace(folder.CustomOutputRoot)
                ? Path.GetFullPath(folder.CustomOutputRoot)
                : null;

            foreach (string clipPath in EnumerateSourceVideoFiles(sourceRoot, customRoot))
            {
                var job = TryEnqueueClip(clipPath, folder, sourceRoot);
                if (job != null) enqueued.Add(job);
            }

            folder.LastScanUtc = DateTime.UtcNow;
            return enqueued;
        }

        /// <summary>
        /// Enqueues a single clip or all clips inside a dropped folder using the provided settings snapshot.
        /// </summary>
        public List<ProxyJobItem> EnqueuePaths(IEnumerable<string> paths, ProxyWatchFolder settingsTemplate)
        {
            var enqueued = new List<ProxyJobItem>();
            foreach (var rawPath in paths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                if (File.Exists(rawPath))
                {
                    string root = Path.GetDirectoryName(Path.GetFullPath(rawPath)) ?? string.Empty;
                    var job = TryEnqueueClip(rawPath, settingsTemplate, root);
                    if (job != null) enqueued.Add(job);
                }
                else if (Directory.Exists(rawPath))
                {
                    string root = Path.GetFullPath(rawPath);
                    string? customRoot = settingsTemplate.OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored &&
                                         !string.IsNullOrWhiteSpace(settingsTemplate.CustomOutputRoot)
                        ? Path.GetFullPath(settingsTemplate.CustomOutputRoot)
                        : null;

                    foreach (var clip in EnumerateSourceVideoFiles(root, customRoot))
                    {
                        var job = TryEnqueueClip(clip, settingsTemplate, root);
                        if (job != null) enqueued.Add(job);
                    }
                }
            }
            return enqueued;
        }

        public ProxyJobItem? TryEnqueueClip(
            string sourceClipPath,
            ProxyWatchFolder settings,
            string? sourceRootOverride = null,
            string? explicitOutputPath = null,
            IEnumerable<string>? additionalMirrorOutputs = null,
            string? projectRelativeCloudPath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceClipPath) || !File.Exists(sourceClipPath))
                return null;

            if (!IsSupportedVideoFile(sourceClipPath))
                return null;

            string fullSource = Path.GetFullPath(sourceClipPath);
            string outputPath = !string.IsNullOrWhiteSpace(explicitOutputPath)
                ? Path.GetFullPath(explicitOutputPath)
                : settings.ResolveProxyOutputPath(fullSource, sourceRootOverride);

            var mirrors = additionalMirrorOutputs != null
                ? additionalMirrorOutputs
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(Path.GetFullPath)
                    .Where(p => !string.Equals(p, outputPath, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : new List<string>();

            // Smart Skip: primary + all mirrors already have up-to-date, non-empty proxies
            if (IsProxyUpToDate(fullSource, outputPath) &&
                mirrors.All(m => IsProxyUpToDate(fullSource, m)))
                return null;

            // Active-Write Safety: never transcode a clip still being copied or offloaded
            if (MultiFolderSyncEngine.IsFileActivelyBeingWritten(fullSource))
            {
                LogMessage?.Invoke($"[Proxy] Deferred '{Path.GetFileName(fullSource)}' — file is still being written.");
                return null;
            }

            var snapshot = CloneSettings(settings);
            var job = new ProxyJobItem
            {
                WatchFolderId = settings.Id,
                WatchFolderName = string.IsNullOrWhiteSpace(settings.Name) ? "Manual" : settings.Name,
                SourcePath = fullSource,
                OutputPath = outputPath,
                AdditionalMirrorOutputPaths = mirrors,
                ProjectRelativeCloudPath = projectRelativeCloudPath?.Replace('\\', '/').TrimStart('/') ?? string.Empty,
                SettingsSnapshot = snapshot,
                Status = ProxyJobStatus.Queued,
                StatusDetail = _isPaused ? "Queued (Paused)" : "Queued"
            };

            // Avoid duplicate queue entries for the same source file
            if (!_activeJobs.TryAdd(fullSource, job))
                return null;

            _queue.Writer.TryWrite(job);
            JobEnqueued?.Invoke(job);
            return job;
        }

        public static bool IsProxyUpToDate(string sourceClipPath, string proxyOutputPath)
        {
            try
            {
                if (!File.Exists(proxyOutputPath)) return false;
                var proxyInfo = new FileInfo(proxyOutputPath);
                if (proxyInfo.Length < 1024) return false; // reject empty or truncated header leftovers
                var srcInfo = new FileInfo(sourceClipPath);
                return proxyInfo.LastWriteTimeUtc >= srcInfo.LastWriteTimeUtc;
            }
            catch
            {
                return false;
            }
        }

        public int GetActiveOrQueuedCountForFolder(ProxyWatchFolder folder)
        {
            if (folder == null || string.IsNullOrWhiteSpace(folder.SourceFolderPath)) return 0;
            string root = Path.GetFullPath(folder.SourceFolderPath).TrimEnd('\\') + "\\";
            return _activeJobs.Values.Count(j => j.SourcePath.StartsWith(root, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Collects all generated proxies belonging to a Watch Folder into a clean delivery folder,
        /// preserving relative subfolder structure (just like Blackmagic Proxy Generator's "Extract Proxies").
        /// </summary>
        public async Task<(int Copied, long TotalBytes)> ExtractProxiesAsync(
            ProxyWatchFolder folder,
            string destinationRoot,
            CancellationToken ct = default)
        {
            if (folder == null || string.IsNullOrWhiteSpace(destinationRoot))
                return (0, 0);

            string destFull = Path.GetFullPath(destinationRoot);
            Directory.CreateDirectory(destFull);

            var proxyFiles = FindExistingProxiesForWatchFolder(folder);
            int copied = 0;
            long totalBytes = 0;

            string baseRoot = folder.OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored &&
                              !string.IsNullOrWhiteSpace(folder.CustomOutputRoot)
                ? Path.GetFullPath(folder.CustomOutputRoot)
                : Path.GetFullPath(folder.SourceFolderPath);

            foreach (var proxyFile in proxyFiles)
            {
                ct.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(baseRoot, proxyFile);
                string target = Path.Combine(destFull, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                await using var src = new FileStream(proxyFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
                await using var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true);
                await src.CopyToAsync(dst, ct);

                copied++;
                totalBytes += src.Length;
            }

            return (copied, totalBytes);
        }

        /// <summary>
        /// Safely deletes generated proxies for a Watch Folder without ever touching camera originals.
        /// </summary>
        public int DeleteProxies(ProxyWatchFolder folder)
        {
            if (folder == null) return 0;
            var proxyFiles = FindExistingProxiesForWatchFolder(folder);
            int deleted = 0;

            foreach (var pf in proxyFiles)
            {
                try
                {
                    File.Delete(pf);
                    deleted++;

                    // Remove now-empty \Proxy\ subfolder if applicable
                    string? parent = Path.GetDirectoryName(pf);
                    if (!string.IsNullOrEmpty(parent) &&
                        string.Equals(Path.GetFileName(parent), "Proxy", StringComparison.OrdinalIgnoreCase) &&
                        Directory.Exists(parent) &&
                        !Directory.EnumerateFileSystemEntries(parent).Any())
                    {
                        Directory.Delete(parent);
                    }
                }
                catch { }
            }

            return deleted;
        }

        public List<string> FindExistingProxiesForWatchFolder(ProxyWatchFolder folder)
        {
            var results = new List<string>();
            if (folder == null) return results;

            if (folder.OutputMode == ProxyOutputLocationMode.DedicatedProxyRootMirrored)
            {
                if (string.IsNullOrWhiteSpace(folder.CustomOutputRoot) || !Directory.Exists(folder.CustomOutputRoot))
                    return results;

                string outRoot = Path.GetFullPath(folder.CustomOutputRoot);
                bool overlapsSource = !string.IsNullOrWhiteSpace(folder.SourceFolderPath) &&
                                      ArePathsOverlapping(folder.SourceFolderPath, outRoot);

                // Safety Rule: NEVER return arbitrary .mp4/.mov/.mxf camera originals!
                // If IncludeProxySubfolderInMirror is true OR CustomOutputRoot overlaps SourceFolderPath,
                // ONLY match files strictly inside a "Proxy" subfolder OR exact resolved outputs of known source clips!
                var exactExpectedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(folder.SourceFolderPath) && Directory.Exists(folder.SourceFolderPath))
                {
                    string srcRoot = Path.GetFullPath(folder.SourceFolderPath);
                    foreach (var srcClip in EnumerateSourceVideoFiles(srcRoot, overlapsSource ? null : outRoot))
                    {
                        string resolved = folder.ResolveProxyOutputPath(srcClip, srcRoot);
                        if (!string.Equals(resolved, srcClip, StringComparison.OrdinalIgnoreCase))
                        {
                            exactExpectedOutputs.Add(resolved);
                        }
                    }
                }

                foreach (var file in SafeEnumerateFiles(outRoot))
                {
                    string ext = Path.GetExtension(file);
                    if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".mxf", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? parentName = Path.GetFileName(Path.GetDirectoryName(file));
                    bool insideProxySubfolder = string.Equals(parentName, "Proxy", StringComparison.OrdinalIgnoreCase);

                    if (insideProxySubfolder || (!overlapsSource && exactExpectedOutputs.Contains(file)))
                    {
                        results.Add(file);
                    }
                }
                return results;
            }

            // Beside Originals: only collect files strictly inside a "Proxy" subfolder
            if (string.IsNullOrWhiteSpace(folder.SourceFolderPath) || !Directory.Exists(folder.SourceFolderPath))
                return results;

            foreach (var file in SafeEnumerateFiles(Path.GetFullPath(folder.SourceFolderPath)))
            {
                string? parentName = Path.GetFileName(Path.GetDirectoryName(file));
                if (string.Equals(parentName, "Proxy", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(file);
                }
            }
            return results;
        }

        private async Task WorkerLoopAsync(CancellationToken engineToken)
        {
            try
            {
                await foreach (var job in _queue.Reader.ReadAllAsync(engineToken))
                {
                    while (_isPaused && !engineToken.IsCancellationRequested)
                    {
                        await Task.Delay(250, engineToken);
                    }

                    _isProcessingJob = true;
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(engineToken);
                    _activeJobCts = linkedCts;

                    try
                    {
                        job.Status = ProxyJobStatus.Transcoding;
                        JobStarted?.Invoke(job);
                        await ProcessSingleJobAsync(job, linkedCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        job.Status = ProxyJobStatus.Cancelled;
                        job.StatusDetail = "Cancelled";
                    }
                    catch (Exception ex)
                    {
                        job.Status = ProxyJobStatus.Failed;
                        job.StatusDetail = ex.Message;
                        LogMessage?.Invoke($"[Proxy] Failed '{job.SourceFileName}': {ex.Message}");
                    }
                    finally
                    {
                        _activeJobCts = null;
                        _isProcessingJob = false;
                        _activeJobs.TryRemove(job.SourcePath, out _);
                        JobCompleted?.Invoke(job);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
        }

        private async Task ProcessSingleJobAsync(ProxyJobItem job, CancellationToken ct)
        {
            if (!File.Exists(job.SourcePath))
            {
                job.Status = ProxyJobStatus.Failed;
                job.StatusDetail = "Source file no longer exists";
                return;
            }

            // Re-check Active-Write right before starting
            if (MultiFolderSyncEngine.IsFileActivelyBeingWritten(job.SourcePath))
            {
                job.Status = ProxyJobStatus.Skipped;
                job.StatusDetail = "Skipped (still being written)";
                return;
            }

            // Re-check Smart Skip
            if (IsProxyUpToDate(job.SourcePath, job.OutputPath))
            {
                job.Status = ProxyJobStatus.Skipped;
                job.StatusDetail = "Already up to date";
                job.ProgressPercent = 100;
                return;
            }

            var caps = DetectCapabilities();
            string ext = Path.GetExtension(job.SourcePath);

            if (ext.Equals(".braw", StringComparison.OrdinalIgnoreCase))
            {
                if (!OperatingSystem.IsWindows() || !BlackmagicRawBridge.IsAvailable)
                {
                    job.Status = ProxyJobStatus.Failed;
                    job.StatusDetail = "BlackmagicRawAPI.dll not available on this platform.";
                    return;
                }
                if (!caps.HasFfmpeg)
                {
                    job.Status = ProxyJobStatus.Failed;
                    job.StatusDetail = "ffmpeg not found in PATH (required to encode decoded BRAW frames).";
                    return;
                }

                await ProcessBrawJobAsync(caps, job, ct);
                return;
            }

            if (ext.Equals(".ari", StringComparison.OrdinalIgnoreCase) || ext.Equals(".arx", StringComparison.OrdinalIgnoreCase))
            {
                if (!caps.HasArriArtCmd)
                {
                    job.Status = ProxyJobStatus.Failed;
                    job.StatusDetail = "ARRI Reference Tool (art-cmd) not installed";
                    return;
                }
            }

            if (ext.Equals(".r3d", StringComparison.OrdinalIgnoreCase))
            {
                if (!caps.HasRedline)
                {
                    job.Status = ProxyJobStatus.Failed;
                    job.StatusDetail = "REDline CLI not installed";
                    return;
                }
            }

            if (!caps.HasFfmpeg)
            {
                job.Status = ProxyJobStatus.Failed;
                job.StatusDetail = "ffmpeg not found in PATH";
                return;
            }

            job.Status = ProxyJobStatus.Transcoding;
            job.StatusDetail = "Probing metadata...";
            job.ProgressPercent = 0;

            var meta = _probeService.ProbeVideoMetadata(job.SourcePath);
            double durationSec = meta?.DurationSeconds ?? 0;
            double clipFps = ParseFpsOrDefault(meta?.Framerate, 25.0);
            string startTimecode = !string.IsNullOrWhiteSpace(meta?.TimeCode) &&
                                   meta.TimeCode != "00:00:00:00" &&
                                   StrictSmpteTimecodeRegex.IsMatch(meta.TimeCode.Trim())
                ? meta.TimeCode.Trim()
                : string.Empty;

            Directory.CreateDirectory(Path.GetDirectoryName(job.OutputPath)!);
            string tempOut = job.OutputPath + ".fr_proxy_tmp" + Path.GetExtension(job.OutputPath);
            bool movedToFinal = false;

            // Try GPU encoder first if requested & available; fall back to CPU automatically if GPU fails
            bool useGpu = job.SettingsSnapshot.UseHardwareAcceleration &&
                          ((job.SettingsSnapshot.CodecPreset == ProxyCodecPreset.H264Editorial && !string.IsNullOrEmpty(caps.PreferredH264GpuEncoder)) ||
                           (job.SettingsSnapshot.CodecPreset == ProxyCodecPreset.H265Compact && !string.IsNullOrEmpty(caps.PreferredHevcGpuEncoder)));

            try
            {
                (bool ok, string err, string encoderUsed) result;
                if (useGpu)
                {
                    result = await RunFfmpegTranscodeAsync(caps, job, tempOut, durationSec, clipFps, startTimecode, allowGpu: true, ct);
                    if (!result.ok && !ct.IsCancellationRequested)
                    {
                        LogMessage?.Invoke($"[Proxy] GPU encode ({result.encoderUsed}) failed on '{job.SourceFileName}', retrying on CPU...");
                        CleanupTempFileWithRetry(tempOut);
                        result = await RunFfmpegTranscodeAsync(caps, job, tempOut, durationSec, clipFps, startTimecode, allowGpu: false, ct);
                    }
                }
                else
                {
                    result = await RunFfmpegTranscodeAsync(caps, job, tempOut, durationSec, clipFps, startTimecode, allowGpu: false, ct);
                }

                if (ct.IsCancellationRequested)
                {
                    job.Status = ProxyJobStatus.Cancelled;
                    job.StatusDetail = "Cancelled";
                    return;
                }

                if (!result.ok || !File.Exists(tempOut) || new FileInfo(tempOut).Length < 1024)
                {
                    job.Status = ProxyJobStatus.Failed;
                    job.StatusDetail = string.IsNullOrWhiteSpace(result.err) ? "ffmpeg exited with error" : result.err;
                    return;
                }

                File.Move(tempOut, job.OutputPath, overwrite: true);
                movedToFinal = true;
                int mirroredCount = MirrorCompletedProxy(job.OutputPath, job.AdditionalMirrorOutputPaths);
                var outInfo = new FileInfo(job.OutputPath);
                job.OutputSizeBytes = outInfo.Length;
                job.EncoderUsed = result.encoderUsed;
                job.ProgressPercent = 100;
                job.CompletedUtc = DateTime.UtcNow;
                job.Status = ProxyJobStatus.Completed;
                string mirrorNote = mirroredCount > 0 ? $" • +{mirroredCount} backup(s)" : string.Empty;
                job.StatusDetail = $"Done ({FormatBytes(outInfo.Length)} • {result.encoderUsed}{mirrorNote})";
                LogMessage?.Invoke($"[Proxy] Completed '{job.OutputFileName}' via {result.encoderUsed} ({FormatBytes(outInfo.Length)}{mirrorNote})");
            }
            finally
            {
                if (!movedToFinal)
                {
                    CleanupTempFileWithRetry(tempOut);
                    TryRemoveEmptyProxyFolder(Path.GetDirectoryName(job.OutputPath));
                }
            }
        }

        private async Task<(bool Ok, string Error, string EncoderUsed)> RunFfmpegTranscodeAsync(
            ProxyDecoderCapabilities caps,
            ProxyJobItem job,
            string tempOutputPath,
            double durationSec,
            double clipFps,
            string startTimecode,
            bool allowGpu,
            CancellationToken ct)
        {
            var settings = job.SettingsSnapshot;
            string encoder = ResolveVideoEncoder(caps, settings.CodecPreset, allowGpu);
            job.EncoderUsed = encoder;
            job.StatusDetail = $"Encoding ({encoder})...";

            var tempFilterArtifacts = new List<string>();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = caps.FfmpegPath,
                    WorkingDirectory = Path.GetTempPath(), // Velopack safety: never lock app current\ folder
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-v");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-progress");
                psi.ArgumentList.Add("pipe:1");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(job.SourcePath);

                // Map primary video + all audio streams (skip data/subtitle streams that break MP4 muxing)
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("0:v:0");
                psi.ArgumentList.Add("-map");
                psi.ArgumentList.Add("0:a?");

                // Build video filter chain: scale -> optional .cube LUT -> optional burn-ins -> pixel format
                string vf = BuildVideoFilterChain(settings, job.SourceFileName, startTimecode, clipFps, tempFilterArtifacts);
                if (!string.IsNullOrWhiteSpace(vf))
                {
                    psi.ArgumentList.Add("-vf");
                    psi.ArgumentList.Add(vf);
                }

                AppendEncoderArguments(psi, settings, encoder, startTimecode);
                psi.ArgumentList.Add(tempOutputPath);

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (false, "Could not launch ffmpeg process", encoder);
                ChildProcessJobTracker.Attach(proc);

                var stderrBuffer = new List<string>();
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data) && stderrBuffer.Count < 12)
                        stderrBuffer.Add(e.Data.Trim());
                };
                proc.BeginErrorReadLine();

                using var reg = ct.Register(() =>
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                });

                // Parse -progress pipe:1 key=value lines
                while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    if (line.StartsWith("fps=", StringComparison.OrdinalIgnoreCase) &&
                        double.TryParse(line.AsSpan(4), NumberStyles.Float, CultureInfo.InvariantCulture, out double fps))
                    {
                        job.CurrentFps = fps;
                    }
                    else if (durationSec > 0.05 &&
                             line.StartsWith("out_time_us=", StringComparison.OrdinalIgnoreCase) &&
                             long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) &&
                             us >= 0)
                    {
                        double pct = (us / 1_000_000.0) / durationSec * 100.0;
                        job.ProgressPercent = Math.Min(99.5, pct);
                    }
                }

                await proc.WaitForExitAsync(ct);
                bool ok = proc.ExitCode == 0;
                string err = stderrBuffer.Count > 0 ? string.Join(" | ", stderrBuffer) : string.Empty;
                return (ok, err, encoder);
            }
            finally
            {
                foreach (var tf in tempFilterArtifacts) CleanupTempFileWithRetry(tf);
            }
        }

        private static string ResolveVideoEncoder(ProxyDecoderCapabilities caps, ProxyCodecPreset preset, bool allowGpu) => preset switch
        {
            ProxyCodecPreset.H264Editorial => (allowGpu && !string.IsNullOrEmpty(caps.PreferredH264GpuEncoder))
                ? caps.PreferredH264GpuEncoder
                : "libx264",
            ProxyCodecPreset.H265Compact => (allowGpu && !string.IsNullOrEmpty(caps.PreferredHevcGpuEncoder))
                ? caps.PreferredHevcGpuEncoder
                : "libx265",
            ProxyCodecPreset.ProRes422Proxy => "prores_ks",
            ProxyCodecPreset.DnxhrLb => "dnxhd",
            _ => "libx264"
        };

        private static string BuildVideoFilterChain(
            ProxyWatchFolder settings,
            string clipName,
            string startTimecode,
            double clipFps,
            List<string> tempArtifacts)
        {
            var filters = new List<string>();

            // 1. Resolution scale (preserve aspect ratio, guarantee even dimensions for H.264/HEVC/ProRes)
            string scaleFilter = settings.ResolutionMode switch
            {
                ProxyResolutionMode.HD1080p => "scale='min(1920,iw)':'min(1080,ih)':force_original_aspect_ratio=decrease,scale=trunc(iw/2)*2:trunc(ih/2)*2",
                ProxyResolutionMode.HD720p => "scale='min(1280,iw)':'min(720,ih)':force_original_aspect_ratio=decrease,scale=trunc(iw/2)*2:trunc(ih/2)*2",
                ProxyResolutionMode.HalfSource => "scale=trunc(iw/4)*2:trunc(ih/4)*2",
                ProxyResolutionMode.QuarterSource => "scale=trunc(iw/8)*2:trunc(ih/8)*2",
                _ => "scale='min(1920,iw)':'min(1080,ih)':force_original_aspect_ratio=decrease,scale=trunc(iw/2)*2:trunc(ih/2)*2"
            };
            filters.Add(scaleFilter);

            // 2. Optional .cube 3D LUT — stage into clean ASCII %TEMP%\fr_lut_<guid>.cube when path contains
            // apostrophes, semicolons, or filter metacharacters so libavfilter never breaks!
            if (!string.IsNullOrWhiteSpace(settings.LutCubePath) && File.Exists(settings.LutCubePath))
            {
                string lutPathToUse = settings.LutCubePath;
                if (lutPathToUse.IndexOfAny(new[] { '\'', ';', ',', '[', ']' }) >= 0)
                {
                    string safeLutCopy = Path.Combine(Path.GetTempPath(), $"fr_lut_{Guid.NewGuid():N}.cube");
                    File.Copy(lutPathToUse, safeLutCopy, overwrite: true);
                    tempArtifacts.Add(safeLutCopy);
                    lutPathToUse = safeLutCopy;
                }
                string escapedLut = EscapeFfmpegFilterPath(lutPathToUse);
                filters.Add($"lut3d=file='{escapedLut}'");
            }

            // 3. Optional Clip Name / Timecode Burn-In (uses UTF-8 textfile + expansion=none so %, ', ;, [] in clip names are 100% immune to injection!)
            string fontPath = FindSystemMonospaceFont();
            if (!string.IsNullOrEmpty(fontPath))
            {
                string escapedFont = EscapeFfmpegFilterPath(fontPath);
                if (settings.BurnInClipName)
                {
                    string txtPath = Path.Combine(Path.GetTempPath(), $"fr_drawtext_{Guid.NewGuid():N}.txt");
                    File.WriteAllText(txtPath, clipName ?? string.Empty, new UTF8Encoding(false));
                    tempArtifacts.Add(txtPath);
                    string escapedTxt = EscapeFfmpegFilterPath(txtPath);
                    filters.Add($"drawtext=fontfile='{escapedFont}':textfile='{escapedTxt}':expansion=none:x=24:y=20:fontsize=22:fontcolor=white@0.85:box=1:boxcolor=black@0.45:boxborderw=6");
                }
                if (settings.BurnInTimecode)
                {
                    string tc = !string.IsNullOrWhiteSpace(startTimecode) && StrictSmpteTimecodeRegex.IsMatch(startTimecode.Trim())
                        ? startTimecode.Trim()
                        : "00:00:00:00";
                    string escapedTc = tc.Replace(":", "\\:");
                    string rateStr = (clipFps > 1.0 && clipFps <= 240.0 ? clipFps : 25.0).ToString("0.###", CultureInfo.InvariantCulture);
                    filters.Add($"drawtext=fontfile='{escapedFont}':timecode='{escapedTc}':rate={rateStr}:x=(w-tw)/2:y=h-th-24:fontsize=26:fontcolor=white@0.9:box=1:boxcolor=black@0.5:boxborderw=6");
                }
            }

            return string.Join(",", filters);
        }

        private static double ParseFpsOrDefault(string? fpsText, double fallback)
        {
            if (string.IsNullOrWhiteSpace(fpsText)) return fallback;
            if (double.TryParse(fpsText, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 1.0 && d <= 240.0)
                return d;
            return fallback;
        }

        private static string EscapeFfmpegFilterPath(string path)
            => path.Replace("\\", "/").Replace(":", "\\:").Replace("'", "\\'");

        private static string EscapeFfmpegDrawtext(string text)
            => text.Replace("\\", "\\\\").Replace(":", "\\:").Replace("'", "\\'");

        private static string FindSystemMonospaceFont()
        {
            string[] candidates =
            {
                @"C:\Windows\Fonts\consola.ttf",
                @"C:\Windows\Fonts\arial.ttf",
                @"C:\Windows\Fonts\segoeui.ttf"
            };
            return candidates.FirstOrDefault(File.Exists) ?? string.Empty;
        }

        private static IEnumerable<string> EnumerateSourceVideoFiles(string rootDir, string? excludedOutputRoot)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);
            string? normExcluded = !string.IsNullOrWhiteSpace(excludedOutputRoot)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(excludedOutputRoot))
                : null;
            string? excludedWithSep = normExcluded != null
                ? (normExcluded.EndsWith(Path.DirectorySeparatorChar) ? normExcluded : normExcluded + Path.DirectorySeparatorChar)
                : null;

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                string normCur = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
                if (normExcluded != null &&
                    !string.Equals(normExcluded, Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir)), StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(normCur, normExcluded, StringComparison.OrdinalIgnoreCase) ||
                     current.StartsWith(excludedWithSep!, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                string dirName = Path.GetFileName(current);
                if (!string.Equals(current, rootDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(dirName, "Proxy", StringComparison.OrdinalIgnoreCase) ||
                        dirName.StartsWith(".filmrausch", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dirName, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dirName, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(current); } catch { continue; }
                foreach (var f in files)
                {
                    if (f.Contains(".fr_proxy_tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsSupportedVideoFile(f)) yield return f;
                }

                IEnumerable<string> subdirs;
                try { subdirs = Directory.EnumerateDirectories(current); } catch { continue; }
                foreach (var sub in subdirs) stack.Push(sub);
            }
        }

        private static IEnumerable<string> SafeEnumerateFiles(string rootDir)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(cur); } catch { continue; }
                foreach (var f in files) yield return f;

                IEnumerable<string> dirs;
                try { dirs = Directory.EnumerateDirectories(cur); } catch { continue; }
                foreach (var d in dirs) stack.Push(d);
            }
        }

        private static ProxyWatchFolder CloneSettings(ProxyWatchFolder src) => new()
        {
            Id = src.Id,
            Name = src.Name,
            ProjectId = src.ProjectId,
            SourceFolderPath = src.SourceFolderPath,
            OutputMode = src.OutputMode,
            CustomOutputRoot = src.CustomOutputRoot,
            IncludeProxySubfolderInMirror = src.IncludeProxySubfolderInMirror,
            CodecPreset = src.CodecPreset,
            ResolutionMode = src.ResolutionMode,
            BitrateMbps = src.BitrateMbps,
            UseHardwareAcceleration = src.UseHardwareAcceleration,
            LutCubePath = src.LutCubePath,
            BurnInTimecode = src.BurnInTimecode,
            BurnInClipName = src.BurnInClipName,
            AutoWatch = src.AutoWatch,
            AutoQueueToCloudDelivery = src.AutoQueueToCloudDelivery,
            AutoCloudTargetIds = src.AutoCloudTargetIds != null ? new List<string>(src.AutoCloudTargetIds) : new List<string>(),
            AutoCloudCustomSubFolder = src.AutoCloudCustomSubFolder ?? string.Empty
        };

        private static string QueryFfmpegEncoders(string ffmpegPath)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-encoders");

                using var proc = Process.Start(psi);
                if (proc == null) return string.Empty;
                proc.BeginErrorReadLine();
                string output = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(5000))
                {
                    try { proc.Kill(); } catch { }
                    return string.Empty;
                }
                return output;
            }
            catch
            {
                return string.Empty;
            }
        }

        private async Task ProcessBrawJobAsync(ProxyDecoderCapabilities caps, ProxyJobItem job, CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows()) return;

            job.Status = ProxyJobStatus.Transcoding;
            job.StatusDetail = "Opening Blackmagic RAW clip...";
            job.ProgressPercent = 0;

            var info = BlackmagicRawBridge.ReadClipInfo(job.SourcePath);
            if (info == null || info.FrameCount == 0 || info.Width == 0 || info.Height == 0)
            {
                job.Status = ProxyJobStatus.Failed;
                job.StatusDetail = "Could not read Blackmagic RAW clip metadata.";
                return;
            }

            // Pick fastest BRAW decode scale that still meets or exceeds target proxy resolution
            BlackmagicRawResolutionScale scale = job.SettingsSnapshot.ResolutionMode switch
            {
                ProxyResolutionMode.QuarterSource => BlackmagicRawResolutionScale.Quarter,
                ProxyResolutionMode.HalfSource => BlackmagicRawResolutionScale.Half,
                ProxyResolutionMode.HD720p => info.Width >= 5120 ? BlackmagicRawResolutionScale.Quarter : (info.Width >= 2560 ? BlackmagicRawResolutionScale.Half : BlackmagicRawResolutionScale.Full),
                _ => info.Width >= 3840 ? BlackmagicRawResolutionScale.Half : BlackmagicRawResolutionScale.Full
            };

            string tempWav = Path.Combine(Path.GetTempPath(), $"fr_braw_audio_{Guid.NewGuid():N}.wav");
            bool hasAudio = BlackmagicRawBridge.TryExtractAudioToWav(job.SourcePath, tempWav);

            Directory.CreateDirectory(Path.GetDirectoryName(job.OutputPath)!);
            string tempOut = job.OutputPath + ".fr_proxy_tmp" + Path.GetExtension(job.OutputPath);
            bool movedToFinal = false;

            bool useGpu = job.SettingsSnapshot.UseHardwareAcceleration &&
                          ((job.SettingsSnapshot.CodecPreset == ProxyCodecPreset.H264Editorial && !string.IsNullOrEmpty(caps.PreferredH264GpuEncoder)) ||
                           (job.SettingsSnapshot.CodecPreset == ProxyCodecPreset.H265Compact && !string.IsNullOrEmpty(caps.PreferredHevcGpuEncoder)));

            try
            {
                var result = await RunBrawPipedEncodeAsync(caps, job, info, scale, hasAudio ? tempWav : null, tempOut, allowGpu: useGpu, ct);
                if (!result.Ok && useGpu && !ct.IsCancellationRequested)
                {
                    LogMessage?.Invoke($"[Proxy] GPU encode ({result.EncoderUsed}) failed for BRAW '{job.SourceFileName}', retrying on CPU...");
                    CleanupTempFileWithRetry(tempOut);
                    result = await RunBrawPipedEncodeAsync(caps, job, info, scale, hasAudio ? tempWav : null, tempOut, allowGpu: false, ct);
                }

                if (ct.IsCancellationRequested)
                {
                    job.Status = ProxyJobStatus.Cancelled;
                    job.StatusDetail = "Cancelled";
                    return;
                }

                if (!result.Ok || !File.Exists(tempOut) || new FileInfo(tempOut).Length < 1024)
                {
                    job.Status = ProxyJobStatus.Failed;
                    job.StatusDetail = string.IsNullOrWhiteSpace(result.Error) ? "BRAW transcode failed" : result.Error;
                    return;
                }

                File.Move(tempOut, job.OutputPath, overwrite: true);
                movedToFinal = true;
                int mirroredCount = MirrorCompletedProxy(job.OutputPath, job.AdditionalMirrorOutputPaths);
                var outInfo = new FileInfo(job.OutputPath);
                job.OutputSizeBytes = outInfo.Length;
                job.EncoderUsed = $"BRAW + {result.EncoderUsed}";
                job.ProgressPercent = 100;
                job.CompletedUtc = DateTime.UtcNow;
                job.Status = ProxyJobStatus.Completed;
                string mirrorNote = mirroredCount > 0 ? $" • +{mirroredCount} backup(s)" : string.Empty;
                job.StatusDetail = $"Done ({FormatBytes(outInfo.Length)} • BRAW + {result.EncoderUsed}{mirrorNote})";
                LogMessage?.Invoke($"[Proxy] Completed BRAW '{job.OutputFileName}' via {result.EncoderUsed} ({FormatBytes(outInfo.Length)}{mirrorNote})");
            }
            finally
            {
                if (!movedToFinal)
                {
                    CleanupTempFileWithRetry(tempOut);
                    TryRemoveEmptyProxyFolder(Path.GetDirectoryName(job.OutputPath));
                }
                CleanupTempFileWithRetry(tempWav);
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private async Task<(bool Ok, string Error, string EncoderUsed)> RunBrawPipedEncodeAsync(
            ProxyDecoderCapabilities caps,
            ProxyJobItem job,
            BrawClipInfo info,
            BlackmagicRawResolutionScale scale,
            string? tempWavPath,
            string tempOutputPath,
            bool allowGpu,
            CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows())
                return (false, "BRAW decoding requires Windows.", string.Empty);

            var settings = job.SettingsSnapshot;
            string encoder = ResolveVideoEncoder(caps, settings.CodecPreset, allowGpu);
            job.EncoderUsed = $"BRAW + {encoder}";
            job.StatusDetail = $"Decoding BRAW -> {encoder}...";

            Process? ffmpegProc = null;
            var stderrBuffer = new List<string>();
            var tempFilterArtifacts = new List<string>();
            var sw = Stopwatch.StartNew();

            using var cancelKillReg = ct.Register(() =>
            {
                try
                {
                    var p = ffmpegProc;
                    if (p != null && !p.HasExited) p.Kill(entireProcessTree: true);
                }
                catch { }
            });

            try
            {
                string safeBrawTc = !string.IsNullOrWhiteSpace(info.StartTimecode) && StrictSmpteTimecodeRegex.IsMatch(info.StartTimecode.Trim())
                    ? info.StartTimecode.Trim()
                    : string.Empty;
                double brawFps = info.FrameRate > 0.01f ? info.FrameRate : 25.0;
                string decodeErr = string.Empty;
                bool decodeOk = await Task.Run(() =>
                {
                    return BlackmagicRawBridge.DecodeAllFramesSequential(
                        job.SourcePath,
                        scale,
                        (rgbaBytes, byteLen, frameW, frameH, frameIdx, totalFrames) =>
                        {
                            if (ffmpegProc == null)
                            {
                                var psi = new ProcessStartInfo
                                {
                                    FileName = caps.FfmpegPath,
                                    WorkingDirectory = Path.GetTempPath(),
                                    RedirectStandardInput = true,
                                    RedirectStandardError = true,
                                    UseShellExecute = false,
                                    CreateNoWindow = true
                                };

                                psi.ArgumentList.Add("-y");
                                psi.ArgumentList.Add("-v");
                                psi.ArgumentList.Add("error");
                                psi.ArgumentList.Add("-f");
                                psi.ArgumentList.Add("rawvideo");
                                psi.ArgumentList.Add("-pix_fmt");
                                psi.ArgumentList.Add("rgba");
                                psi.ArgumentList.Add("-s");
                                psi.ArgumentList.Add($"{frameW}x{frameH}");
                                psi.ArgumentList.Add("-r");
                                psi.ArgumentList.Add(brawFps.ToString("0.###", CultureInfo.InvariantCulture));
                                psi.ArgumentList.Add("-i");
                                psi.ArgumentList.Add("-");

                                if (!string.IsNullOrEmpty(tempWavPath) && File.Exists(tempWavPath))
                                {
                                    psi.ArgumentList.Add("-i");
                                    psi.ArgumentList.Add(tempWavPath);
                                    psi.ArgumentList.Add("-map");
                                    psi.ArgumentList.Add("0:v:0");
                                    psi.ArgumentList.Add("-map");
                                    psi.ArgumentList.Add("1:a:0");
                                    psi.ArgumentList.Add("-shortest");
                                }

                                string vf = BuildVideoFilterChain(settings, job.SourceFileName, safeBrawTc, brawFps, tempFilterArtifacts);
                                if (!string.IsNullOrWhiteSpace(vf))
                                {
                                    psi.ArgumentList.Add("-vf");
                                    psi.ArgumentList.Add(vf);
                                }

                                AppendEncoderArguments(psi, settings, encoder, safeBrawTc);
                                psi.ArgumentList.Add(tempOutputPath);

                                ffmpegProc = Process.Start(psi);
                                if (ffmpegProc == null) return false;
                                ChildProcessJobTracker.Attach(ffmpegProc);

                                ffmpegProc.ErrorDataReceived += (_, e) =>
                                {
                                    if (!string.IsNullOrWhiteSpace(e.Data) && stderrBuffer.Count < 12)
                                        stderrBuffer.Add(e.Data.Trim());
                                };
                                ffmpegProc.BeginErrorReadLine();
                            }

                            if (ffmpegProc.HasExited) return false;
                            ffmpegProc.StandardInput.BaseStream.Write(rgbaBytes, 0, byteLen);

                            if (frameIdx % 4 == 0 || frameIdx + 1 == totalFrames)
                            {
                                double elapsed = sw.Elapsed.TotalSeconds;
                                if (elapsed > 0.1) job.CurrentFps = (frameIdx + 1) / elapsed;
                                job.ProgressPercent = Math.Min(98.0, (frameIdx + 1) * 98.0 / Math.Max(1UL, totalFrames));
                            }
                            return true;
                        },
                        ct,
                        out decodeErr);
                }, ct);

                if (ffmpegProc != null)
                {
                    job.CurrentFps = 0;
                    job.ProgressPercent = 99;
                    job.StatusDetail = "Finalizing MP4...";
                    try { ffmpegProc.StandardInput.BaseStream.Flush(); } catch { }
                    try { ffmpegProc.StandardInput.BaseStream.Close(); } catch { }
                    try { ffmpegProc.StandardInput.Close(); } catch { }
                    try { ffmpegProc.StandardInput.Dispose(); } catch { }

                    using var finCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    finCts.CancelAfter(TimeSpan.FromSeconds(45));
                    try
                    {
                        await ffmpegProc.WaitForExitAsync(finCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        try { if (!ffmpegProc.HasExited) ffmpegProc.Kill(entireProcessTree: true); } catch { }
                        return (false, "ffmpeg timed out while finalizing MP4 output.", encoder);
                    }
                }

                bool ok = decodeOk && ffmpegProc != null && ffmpegProc.ExitCode == 0;
                string err = stderrBuffer.Count > 0
                    ? string.Join(" | ", stderrBuffer)
                    : (!decodeOk ? decodeErr : string.Empty);
                return (ok, err, encoder);
            }
            catch (OperationCanceledException)
            {
                try { if (ffmpegProc != null && !ffmpegProc.HasExited) ffmpegProc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            finally
            {
                ffmpegProc?.Dispose();
                foreach (var tf in tempFilterArtifacts) CleanupTempFileWithRetry(tf);
            }
        }

        private static void AppendEncoderArguments(ProcessStartInfo psi, ProxyWatchFolder settings, string encoder, string startTimecode)
        {
            int bitrate = Math.Clamp(settings.BitrateMbps, 1, 100);
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add(encoder);

            switch (settings.CodecPreset)
            {
                case ProxyCodecPreset.H264Editorial:
                    psi.ArgumentList.Add("-b:v"); psi.ArgumentList.Add($"{bitrate}M");
                    psi.ArgumentList.Add("-maxrate"); psi.ArgumentList.Add($"{bitrate * 2}M");
                    psi.ArgumentList.Add("-bufsize"); psi.ArgumentList.Add($"{bitrate * 2}M");
                    psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("yuv420p");
                    if (encoder == "libx264") { psi.ArgumentList.Add("-preset"); psi.ArgumentList.Add("veryfast"); }
                    else if (encoder == "h264_nvenc") { psi.ArgumentList.Add("-preset"); psi.ArgumentList.Add("p4"); }
                    psi.ArgumentList.Add("-c:a"); psi.ArgumentList.Add("aac");
                    psi.ArgumentList.Add("-b:a"); psi.ArgumentList.Add("192k");
                    psi.ArgumentList.Add("-movflags"); psi.ArgumentList.Add("+faststart");
                    break;
                case ProxyCodecPreset.H265Compact:
                    psi.ArgumentList.Add("-b:v"); psi.ArgumentList.Add($"{bitrate}M");
                    psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("yuv420p");
                    psi.ArgumentList.Add("-tag:v"); psi.ArgumentList.Add("hvc1");
                    if (encoder == "libx265") { psi.ArgumentList.Add("-preset"); psi.ArgumentList.Add("veryfast"); }
                    psi.ArgumentList.Add("-c:a"); psi.ArgumentList.Add("aac");
                    psi.ArgumentList.Add("-b:a"); psi.ArgumentList.Add("160k");
                    psi.ArgumentList.Add("-movflags"); psi.ArgumentList.Add("+faststart");
                    break;
                case ProxyCodecPreset.ProRes422Proxy:
                    psi.ArgumentList.Add("-profile:v"); psi.ArgumentList.Add("0");
                    psi.ArgumentList.Add("-vendor"); psi.ArgumentList.Add("apl0");
                    psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("yuv422p10le");
                    psi.ArgumentList.Add("-c:a"); psi.ArgumentList.Add("pcm_s16le");
                    break;
                case ProxyCodecPreset.DnxhrLb:
                    psi.ArgumentList.Add("-profile:v"); psi.ArgumentList.Add("dnxhr_lb");
                    psi.ArgumentList.Add("-pix_fmt"); psi.ArgumentList.Add("yuv422p");
                    psi.ArgumentList.Add("-c:a"); psi.ArgumentList.Add("pcm_s16le");
                    break;
            }

            if (!string.IsNullOrWhiteSpace(startTimecode) && startTimecode != "00:00:00:00")
            {
                psi.ArgumentList.Add("-timecode");
                psi.ArgumentList.Add(startTimecode);
            }
        }

        private static void CleanupTempFileWithRetry(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    if (!File.Exists(path)) return;
                    File.Delete(path);
                    return;
                }
                catch
                {
                    Thread.Sleep(120);
                }
            }
        }

        private static void TryRemoveEmptyProxyFolder(string? dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) &&
                    string.Equals(Path.GetFileName(dir), "Proxy", StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(dir) &&
                    !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir);
                }
            }
            catch { }
        }

        private int MirrorCompletedProxy(string primaryProxyPath, List<string> mirrorPaths)
        {
            if (mirrorPaths == null || mirrorPaths.Count == 0 || !File.Exists(primaryProxyPath))
                return 0;

            int copied = 0;
            foreach (var target in mirrorPaths)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(target)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    string tmp = target + ".fr_proxy_tmp";
                    File.Copy(primaryProxyPath, tmp, overwrite: true);
                    File.Move(tmp, target, overwrite: true);
                    copied++;
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke($"[Proxy] Warning: Could not mirror proxy to '{target}': {ex.Message}");
                }
            }
            return copied;
        }

        private static string? LocateBlackmagicRawDll()
            => OperatingSystem.IsWindows() ? BlackmagicRawBridge.LocateBlackmagicRawDll() : null;

        private static string? LocateExecutable(params string[] names)
        {
            foreach (var name in names)
            {
                string local = Path.Combine(AppContext.BaseDirectory, name);
                if (File.Exists(local)) return local;
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var name in names)
                {
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), name);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
            }
            return null;
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }

        public void Dispose()
        {
            try { _queue.Writer.TryComplete(); } catch { }
            try { _activeJobCts?.Cancel(); } catch { }
            try { _engineCts.Cancel(); } catch { }
            try { _workerTask.Wait(1500); } catch { }
            _engineCts.Dispose();
        }
    }
}
