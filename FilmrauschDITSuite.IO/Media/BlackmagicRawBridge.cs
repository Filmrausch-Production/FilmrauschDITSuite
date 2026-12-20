using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;

namespace FilmrauschDITSuite.IO.Media
{
    public enum BlackmagicRawResolutionScale : uint
    {
        Full = 0x66756C6C,    // 'full'
        Half = 0x68616C66,    // 'half'
        Quarter = 0x71727472, // 'qrtr'
        Eighth = 0x65697468   // 'eith'
    }

    internal enum BlackmagicRawResourceFormat : uint
    {
        RGBAU8 = 0x72676261, // 'rgba'
        BGRAU8 = 0x62677261  // 'bgra'
    }

    internal enum BlackmagicRawResourceType : uint
    {
        BufferCPU = 0x63707562 // 'cpub'
    }

    internal enum BlackmagicRawPipeline : uint
    {
        CPU = 0x63707562,    // 'cpub'
        CUDA = 0x63756461,   // 'cuda'
        OpenCL = 0x6F70636C  // 'opcl'
    }

    internal enum BlackmagicRawAudioFormat : uint
    {
        PCMLittleEndian = 0x70636D6C // 'pcml'
    }

    public sealed class BrawClipInfo
    {
        public uint Width { get; init; }
        public uint Height { get; init; }
        public float FrameRate { get; init; }
        public ulong FrameCount { get; init; }
        public string StartTimecode { get; init; } = "00:00:00:00";
        public string CameraType { get; init; } = string.Empty;
        public double DurationSeconds => FrameRate > 0.001f ? FrameCount / (double)FrameRate : 0.0;
    }

    /// <summary>
    /// Native Windows COM interop bridge to BlackmagicRawAPI.dll (Blackmagic RAW SDK).
    /// Auto-loads bundled BlackmagicRawAPI\BlackmagicRawAPI.dll (or system installs) using
    /// LOAD_WITH_ALTERED_SEARCH_PATH so companion Decoder/AVX DLLs resolve automatically.
    /// Powers BOTH Daily PDF 4-frame .braw contact strips & metadata AND native .braw Proxy Transcoding.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class BlackmagicRawBridge
    {
        private const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x00000008;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate IntPtr CreateFactoryDelegate();

        private static readonly object LoadLock = new();
        private static IntPtr _dllHandle;
        private static CreateFactoryDelegate? _createFactory;
        private static string? _loadedDllPath;

        public static string? LocateBlackmagicRawDll()
        {
            string[] candidates =
            {
                Path.Combine(AppContext.BaseDirectory, "BlackmagicRawAPI", "BlackmagicRawAPI.dll"),
                Path.Combine(AppContext.BaseDirectory, "BlackmagicRawAPI.dll"),
                @"C:\Program Files (x86)\Blackmagic Design\Blackmagic RAW\Blackmagic RAW SDK\Win\Libraries\BlackmagicRawAPI.dll",
                @"C:\Program Files\Blackmagic Design\DaVinci Resolve\BlackmagicRawAPI.dll",
                @"C:\Program Files\Blackmagic Design\Blackmagic RAW\Blackmagic RAW Player\BlackmagicRawAPI.dll"
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        public static bool IsAvailable => EnsureLoaded(out _);

        public static string? LoadedDllPath
        {
            get
            {
                EnsureLoaded(out _);
                return _loadedDllPath;
            }
        }

        private static bool EnsureLoaded(out string? error)
        {
            if (_createFactory != null)
            {
                error = null;
                return true;
            }

            lock (LoadLock)
            {
                if (_createFactory != null)
                {
                    error = null;
                    return true;
                }

                string? dllPath = LocateBlackmagicRawDll();
                if (string.IsNullOrEmpty(dllPath))
                {
                    error = "BlackmagicRawAPI.dll not found.";
                    return false;
                }

                IntPtr handle = LoadLibraryExW(dllPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH);
                if (handle == IntPtr.Zero)
                {
                    error = $"LoadLibraryExW failed for '{dllPath}' (Win32 error {Marshal.GetLastWin32Error()}).";
                    return false;
                }

                IntPtr proc = GetProcAddress(handle, "CreateBlackmagicRawFactoryInstance");
                if (proc == IntPtr.Zero)
                {
                    error = "CreateBlackmagicRawFactoryInstance export not found in BlackmagicRawAPI.dll.";
                    return false;
                }

                _dllHandle = handle;
                _loadedDllPath = dllPath;
                _createFactory = Marshal.GetDelegateForFunctionPointer<CreateFactoryDelegate>(proc);
                error = null;
                return true;
            }
        }

        private static IBlackmagicRawFactory? CreateFactory()
        {
            if (!EnsureLoaded(out _) || _createFactory == null) return null;
            IntPtr ptr = _createFactory();
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return (IBlackmagicRawFactory)Marshal.GetObjectForIUnknown(ptr);
            }
            finally
            {
                Marshal.Release(ptr);
            }
        }

        /// <summary>
        /// Smoke-tests that BlackmagicRawAPI.dll loads and instantiates IBlackmagicRawFactory + IBlackmagicRaw cleanly.
        /// </summary>
        public static bool TrySelfTest(out string detail)
        {
            IBlackmagicRawFactory? factory = null;
            IBlackmagicRaw? codec = null;
            try
            {
                if (!EnsureLoaded(out string? err))
                {
                    detail = err ?? "Not loaded";
                    return false;
                }

                factory = CreateFactory();
                if (factory == null)
                {
                    detail = "CreateBlackmagicRawFactoryInstance returned null.";
                    return false;
                }

                int hr = factory.CreateCodec(out codec);
                if (hr < 0 || codec == null)
                {
                    detail = $"CreateCodec failed (HRESULT 0x{hr:X8}).";
                    return false;
                }

                detail = $"Loaded '{Path.GetFileName(_loadedDllPath)}' cleanly.";
                return true;
            }
            catch (Exception ex)
            {
                detail = ex.Message;
                return false;
            }
            finally
            {
                SafeReleaseCom(codec);
                SafeReleaseCom(factory);
            }
        }

        public static VideoClipMetadata? ProbeMetadata(string brawPath)
        {
            if (!File.Exists(brawPath)) return null;
            var info = ReadClipInfo(brawPath);
            if (info == null) return null;

            double? bitrateMbps = null;
            try
            {
                if (info.DurationSeconds > 0.05)
                {
                    long bytes = new FileInfo(brawPath).Length;
                    bitrateMbps = (bytes * 8.0) / info.DurationSeconds / 1_000_000.0;
                }
            }
            catch { }

            string fpsStr = info.FrameRate > 0.001f
                ? (Math.Abs(info.FrameRate - Math.Round(info.FrameRate)) < 0.01
                    ? ((int)Math.Round(info.FrameRate)).ToString(CultureInfo.InvariantCulture)
                    : info.FrameRate.ToString("0.###", CultureInfo.InvariantCulture))
                : string.Empty;

            string codecLabel = string.IsNullOrWhiteSpace(info.CameraType)
                ? "Blackmagic RAW"
                : $"Blackmagic RAW ({info.CameraType})";

            string durationFormatted = info.DurationSeconds > 0
                ? TimeSpan.FromSeconds(info.DurationSeconds).ToString(@"hh\:mm\:ss\:fff")
                : string.Empty;

            return new VideoClipMetadata
            {
                BitrateMbps = bitrateMbps,
                Framerate = fpsStr,
                TimeCode = string.IsNullOrWhiteSpace(info.StartTimecode) ? "00:00:00:00" : info.StartTimecode,
                Dimensions = info.Width > 0 && info.Height > 0 ? $"{info.Width} x {info.Height}" : string.Empty,
                Codec = codecLabel,
                Duration = durationFormatted,
                DurationSeconds = info.DurationSeconds
            };
        }

        public static BrawClipInfo? ReadClipInfo(string brawPath)
        {
            IBlackmagicRawFactory? factory = null;
            IBlackmagicRaw? codec = null;
            IBlackmagicRawClip? clip = null;
            try
            {
                factory = CreateFactory();
                if (factory == null) return null;
                if (factory.CreateCodec(out codec) < 0 || codec == null) return null;
                if (codec.OpenClip(brawPath, out clip) < 0 || clip == null) return null;

                clip.GetWidth(out uint w);
                clip.GetHeight(out uint h);
                clip.GetFrameRate(out float fps);
                clip.GetFrameCount(out ulong count);
                string tc = "00:00:00:00";
                try
                {
                    if (count > 0 && clip.GetTimecodeForFrame(0, out string t0) >= 0 && !string.IsNullOrWhiteSpace(t0))
                        tc = t0;
                }
                catch { }

                string cam = string.Empty;
                try
                {
                    if (clip.GetCameraType(out string c) >= 0 && !string.IsNullOrWhiteSpace(c))
                        cam = c;
                }
                catch { }

                return new BrawClipInfo
                {
                    Width = w,
                    Height = h,
                    FrameRate = fps,
                    FrameCount = count,
                    StartTimecode = tc,
                    CameraType = cam
                };
            }
            catch
            {
                return null;
            }
            finally
            {
                SafeReleaseCom(clip);
                SafeReleaseCom(codec);
                SafeReleaseCom(factory);
            }
        }

        /// <summary>
        /// Decodes 4 evenly-spaced frames (10%, 35%, 65%, 90%) from a .braw clip IN PARALLEL
        /// using BlackmagicRawAPI.dll (with IBlackmagicRawReadJobHints for fast reduced-res reading)
        /// and stitches all 4 frames in ONE single ffmpeg invocation!
        /// </summary>
        public static bool TryExtractFourFrameStrip(string brawPath, string outputPngPath, string ffmpegPath)
            => TryExtractContactStrip(brawPath, outputPngPath, ffmpegPath, 4);

        /// <summary>
        /// Decodes N frames (1..12) from a .braw clip in parallel via Blackmagic RAW SDK
        /// and stitches all frames into a single horizontal PNG filmstrip in ONE ffmpeg invocation.
        /// </summary>
        public static bool TryExtractContactStrip(string brawPath, string outputPngPath, string ffmpegPath, int frameCount = 4)
        {
            if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(brawPath)) return false;
            int count = Math.Clamp(frameCount, 1, 12);

            IBlackmagicRawFactory? factory = null;
            IBlackmagicRaw? codec = null;
            IBlackmagicRawClip? clip = null;
            PipelinedDecodeCallback? callback = null;

            try
            {
                factory = CreateFactory();
                if (factory == null) return false;
                if (factory.CreateCodec(out codec) < 0 || codec == null) return false;

                ConfigureOptimalPipeline(codec);

                if (codec.OpenClip(brawPath, out clip) < 0 || clip == null) return false;

                clip.GetWidth(out uint clipW);
                clip.GetFrameCount(out ulong totalFrames);
                if (totalFrames == 0) return false;

                // Eighth scale on 4K/6K/8K is already >=480px wide (more than enough for 320x180 contact strip!)
                var scale = clipW >= 3000 ? BlackmagicRawResolutionScale.Eighth : BlackmagicRawResolutionScale.Quarter;
                callback = new PipelinedDecodeCallback(scale, maxInFlight: Math.Clamp(count, 1, 8));
                if (codec.SetCallback(callback) < 0) return false;

                double[] fractions = MediaProbeService.ComputeStripFractions(count);

                // Submit all N frame read jobs simultaneously (single FlushJobs!)
                for (int i = 0; i < count; i++)
                {
                    ulong idx = totalFrames > 1
                        ? (ulong)Math.Clamp((long)Math.Round((totalFrames - 1) * fractions[i]), 0, (long)(totalFrames - 1))
                        : 0;

                    if (clip.CreateJobReadFrame(idx, out var readJob) < 0 || readJob == null)
                        return false;
                    try
                    {
                        ApplyReadJobHints(readJob, scale);
                        readJob.SetUserData((IntPtr)i);
                        if (readJob.Submit() < 0) return false;
                    }
                    finally
                    {
                        SafeReleaseCom(readJob);
                    }
                }

                codec.FlushJobs();

                var frames = new PipelinedFrame?[count];
                for (int i = 0; i < count; i++)
                {
                    if (!callback.CompletedFrames.TryRemove((ulong)i, out var f) || f.Buffer == null || f.Width == 0 || f.Height == 0)
                        return false;
                    frames[i] = f;
                }

                try
                {
                    uint fw = frames[0]!.Width;
                    uint fh = frames[0]!.Height;
                    Directory.CreateDirectory(Path.GetDirectoryName(outputPngPath)!);

                    // Single ffmpeg invocation: feed N raw RGBA frames -> scale/pad each to 320x180 -> tile=Nx1!
                    var psi = new ProcessStartInfo
                    {
                        FileName = ffmpegPath,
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
                    psi.ArgumentList.Add($"{fw}x{fh}");
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add("-");
                    psi.ArgumentList.Add("-vf");
                    psi.ArgumentList.Add($"scale=320:180:force_original_aspect_ratio=decrease,pad=320:180:(ow-iw)/2:(oh-ih)/2:black,tile={count}x1,format=rgb24");
                    psi.ArgumentList.Add("-frames:v");
                    psi.ArgumentList.Add("1");
                    psi.ArgumentList.Add(outputPngPath);

                    using var proc = Process.Start(psi);
                    if (proc == null) return false;
                    ChildProcessJobTracker.Attach(proc);
                    proc.BeginErrorReadLine();

                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            proc.StandardInput.BaseStream.Write(frames[i]!.Buffer, 0, frames[i]!.Length);
                        }
                        proc.StandardInput.BaseStream.Flush();
                        proc.StandardInput.Close();
                    }
                    catch { }

                    if (!proc.WaitForExit(15000))
                    {
                        try { proc.Kill(); } catch { }
                        return false;
                    }

                    return File.Exists(outputPngPath) && new FileInfo(outputPngPath).Length > 0;
                }
                finally
                {
                    foreach (var f in frames) f?.ReturnBuffer();
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                // Drain in-flight worker jobs and detach COM callback BEFORE disposing ManualResetEventSlim / Pooled buffers!
                if (callback != null) callback.IsShuttingDown = true;
                try { codec?.FlushJobs(); } catch { }
                try { codec?.SetCallback(null!); } catch { }
                callback?.DisposeAllPending();
                SafeReleaseCom(clip);
                SafeReleaseCom(codec);
                SafeReleaseCom(factory);
            }
        }

        /// <summary>
        /// Extracts uncompressed PCM audio from a .braw clip into a standard WAV file (if the clip contains audio).
        /// </summary>
        public static bool TryExtractAudioToWav(string brawPath, string outputWavPath)
        {
            IBlackmagicRawFactory? factory = null;
            IBlackmagicRaw? codec = null;
            IBlackmagicRawClip? clip = null;
            try
            {
                factory = CreateFactory();
                if (factory == null) return false;
                if (factory.CreateCodec(out codec) < 0 || codec == null) return false;
                if (codec.OpenClip(brawPath, out clip) < 0 || clip == null) return false;

                if (clip is not IBlackmagicRawClipAudio audio)
                    return false;

                if (audio.GetAudioChannelCount(out uint channels) < 0 || channels == 0) return false;
                if (audio.GetAudioSampleRate(out uint sampleRate) < 0 || sampleRate == 0) return false;
                if (audio.GetAudioBitDepth(out uint bitDepth) < 0 || bitDepth == 0) return false;
                if (audio.GetAudioSampleCount(out ulong totalSamples) < 0 || totalSamples == 0) return false;

                uint bytesPerSampleFrame = channels * (bitDepth / 8);
                if (bytesPerSampleFrame == 0) return false;

                const uint chunkSamples = 48000;
                uint bufferSize = chunkSamples * bytesPerSampleFrame;
                IntPtr unmanagedBuf = Marshal.AllocHGlobal((int)bufferSize);
                byte[] managedBuf = new byte[bufferSize];

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(outputWavPath)!);
                    using var fs = new FileStream(outputWavPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    // Write placeholder 44-byte WAV header
                    fs.Write(new byte[44], 0, 44);

                    long sampleIndex = 0;
                    long totalAudioBytes = 0;
                    while ((ulong)sampleIndex < totalSamples)
                    {
                        uint toRead = (uint)Math.Min(chunkSamples, totalSamples - (ulong)sampleIndex);
                        int hr = audio.GetAudioSamples(sampleIndex, unmanagedBuf, bufferSize, toRead, out uint samplesRead, out uint bytesRead);
                        if (hr < 0 || samplesRead == 0 || bytesRead == 0) break;

                        Marshal.Copy(unmanagedBuf, managedBuf, 0, (int)bytesRead);
                        fs.Write(managedBuf, 0, (int)bytesRead);
                        sampleIndex += samplesRead;
                        totalAudioBytes += bytesRead;
                    }

                    if (totalAudioBytes == 0)
                    {
                        fs.Close();
                        try { File.Delete(outputWavPath); } catch { }
                        return false;
                    }

                    // Patch WAV header with exact sizes
                    fs.Position = 0;
                    using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: true);
                    bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                    bw.Write((uint)Math.Min(uint.MaxValue, 36 + totalAudioBytes));
                    bw.Write(Encoding.ASCII.GetBytes("WAVE"));
                    bw.Write(Encoding.ASCII.GetBytes("fmt "));
                    bw.Write(16u);
                    bw.Write((ushort)1); // PCM
                    bw.Write((ushort)channels);
                    bw.Write(sampleRate);
                    bw.Write(sampleRate * bytesPerSampleFrame);
                    bw.Write((ushort)bytesPerSampleFrame);
                    bw.Write((ushort)bitDepth);
                    bw.Write(Encoding.ASCII.GetBytes("data"));
                    bw.Write((uint)Math.Min(uint.MaxValue, totalAudioBytes));
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(unmanagedBuf);
                }
            }
            catch
            {
                try { if (File.Exists(outputWavPath)) File.Delete(outputWavPath); } catch { }
                return false;
            }
            finally
            {
                SafeReleaseCom(clip);
                SafeReleaseCom(codec);
                SafeReleaseCom(factory);
            }
        }

        /// <summary>
        /// High-throughput pipelined .braw decoder: keeps up to 8 frames in flight simultaneously
        /// with IBlackmagicRawReadJobHints (reduced-resolution disk reading), AVX2 SIMD, and ArrayPool
        /// buffer reuse — delivering frames in exact sequential order to ffmpeg at real-time+ speeds!
        /// </summary>
        public static bool DecodeAllFramesSequential(
            string brawPath,
            BlackmagicRawResolutionScale scale,
            Func<byte[], int, uint, uint, ulong, ulong, bool> onFrameRgba,
            CancellationToken ct,
            out string errorMessage)
        {
            IBlackmagicRawFactory? factory = null;
            IBlackmagicRaw? codec = null;
            IBlackmagicRawClip? clip = null;
            PipelinedDecodeCallback? callback = null;
            try
            {
                if (!EnsureLoaded(out string? loadErr))
                {
                    errorMessage = loadErr ?? "BlackmagicRawAPI.dll not available.";
                    return false;
                }

                factory = CreateFactory();
                if (factory == null)
                {
                    errorMessage = "Could not create Blackmagic RAW factory.";
                    return false;
                }
                if (factory.CreateCodec(out codec) < 0 || codec == null)
                {
                    errorMessage = "Could not create Blackmagic RAW codec.";
                    return false;
                }

                ConfigureOptimalPipeline(codec);

                const int maxInFlight = 8;
                callback = new PipelinedDecodeCallback(scale, maxInFlight);
                if (codec.SetCallback(callback) < 0)
                {
                    errorMessage = "Could not register BRAW decode callback.";
                    return false;
                }
                if (codec.OpenClip(brawPath, out clip) < 0 || clip == null)
                {
                    errorMessage = "Could not open .braw clip.";
                    return false;
                }

                clip.GetFrameCount(out ulong frameCount);
                if (frameCount == 0)
                {
                    errorMessage = ".braw clip has 0 frames.";
                    return false;
                }

                ulong nextToEmit = 0;
                ulong nextToSubmit = 0;

                // Prime initial sliding window of up to 8 concurrent read/decode jobs
                while (nextToSubmit < frameCount && nextToSubmit < (ulong)maxInFlight)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!SubmitReadFrame(clip, nextToSubmit, scale, out string submitErr))
                    {
                        errorMessage = submitErr;
                        return false;
                    }
                    nextToSubmit++;
                }

                while (nextToEmit < frameCount)
                {
                    ct.ThrowIfCancellationRequested();

                    // Wait until the next sequential frame arrives from the parallel BRAW worker pool (with stall watchdog)
                    PipelinedFrame? readyFrame;
                    long waitStartTicks = Stopwatch.GetTimestamp();
                    while (!callback.CompletedFrames.TryRemove(nextToEmit, out readyFrame))
                    {
                        if (callback.HasFatalError)
                        {
                            errorMessage = callback.FatalErrorMessage;
                            return false;
                        }
                        if (Stopwatch.GetElapsedTime(waitStartTicks).TotalSeconds > 15.0)
                        {
                            errorMessage = $"BRAW decoder timed out waiting for frame {nextToEmit}/{frameCount}.";
                            return false;
                        }
                        ct.ThrowIfCancellationRequested();
                        callback.FrameArrivedEvent.Wait(15, ct);
                        callback.FrameArrivedEvent.Reset();
                    }

                    // Immediately submit a replacement job to keep all 8 pipeline slots saturated!
                    if (nextToSubmit < frameCount)
                    {
                        if (!SubmitReadFrame(clip, nextToSubmit, scale, out string submitErr))
                        {
                            readyFrame.ReturnBuffer();
                            errorMessage = submitErr;
                            return false;
                        }
                        nextToSubmit++;
                    }

                    try
                    {
                        if (!onFrameRgba(readyFrame.Buffer, readyFrame.Length, readyFrame.Width, readyFrame.Height, nextToEmit, frameCount))
                        {
                            errorMessage = "Frame consumer stopped early.";
                            return false;
                        }
                    }
                    finally
                    {
                        readyFrame.ReturnBuffer();
                    }

                    nextToEmit++;
                }

                // All frameCount jobs have already completed; detach callback cleanly before COM release
                try { codec.SetCallback(null!); } catch { }
                errorMessage = string.Empty;
                return true;
            }
            catch (OperationCanceledException)
            {
                errorMessage = "Cancelled";
                throw;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
            finally
            {
                // Drain in-flight native worker threads and detach callback BEFORE disposing ManualResetEventSlim / buffers!
                if (callback != null) callback.IsShuttingDown = true;
                try { codec?.FlushJobs(); } catch { }
                try { codec?.SetCallback(null!); } catch { }
                callback?.DisposeAllPending();
                SafeReleaseCom(clip);
                SafeReleaseCom(codec);
                SafeReleaseCom(factory);
            }
        }

        private static bool SubmitReadFrame(IBlackmagicRawClip clip, ulong frameIdx, BlackmagicRawResolutionScale scale, out string error)
        {
            if (clip.CreateJobReadFrame(frameIdx, out var readJob) < 0 || readJob == null)
            {
                error = $"Failed to create read job for frame {frameIdx}.";
                return false;
            }
            try
            {
                ApplyReadJobHints(readJob, scale);
                readJob.SetUserData((IntPtr)(long)frameIdx);
                if (readJob.Submit() < 0)
                {
                    error = $"Failed to submit read job for frame {frameIdx}.";
                    return false;
                }
                error = string.Empty;
                return true;
            }
            finally
            {
                SafeReleaseCom(readJob);
            }
        }

        private static void ApplyReadJobHints(IBlackmagicRawJob readJob, BlackmagicRawResolutionScale scale)
        {
            try
            {
                if (readJob is IBlackmagicRawReadJobHints hints)
                {
                    hints.SetReaderResolutionScale(scale);
                }
            }
            catch { }
        }

        private static void ConfigureOptimalPipeline(IBlackmagicRaw codec)
        {
            try
            {
                if (codec is IBlackmagicRawConfiguration cfg)
                {
                    cfg.SetPipeline(BlackmagicRawPipeline.CPU, IntPtr.Zero, IntPtr.Zero);
                    cfg.SetCPUThreads(0); // 0 = all optimal cores
                }
                if (codec is IBlackmagicRawConfigurationEx cfgEx)
                {
                    // Prefer AVX2 SIMD instruction set (falls back safely if unsupported)
                    cfgEx.SetInstructionSet(0x61767832); // 'avx2'
                }
            }
            catch { }
        }

        private static bool EncodeRgbaFrameToScaledPng(string ffmpegPath, byte[] rgba, uint width, uint height, string outPngPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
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
            psi.ArgumentList.Add($"{width}x{height}");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add("-");
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("scale=320:180:force_original_aspect_ratio=decrease,pad=320:180:(ow-iw)/2:(oh-ih)/2:black,format=rgb24");
            psi.ArgumentList.Add(outPngPath);

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.BeginErrorReadLine();

            try
            {
                proc.StandardInput.BaseStream.Write(rgba, 0, rgba.Length);
                proc.StandardInput.BaseStream.Flush();
                proc.StandardInput.Close();
            }
            catch { }

            if (!proc.WaitForExit(10000))
            {
                try { proc.Kill(); } catch { }
                return false;
            }
            return File.Exists(outPngPath) && new FileInfo(outPngPath).Length > 0;
        }

        private static void SafeReleaseCom(object? obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }

        private sealed class PipelinedFrame
        {
            public byte[] Buffer { get; init; } = Array.Empty<byte>();
            public int Length { get; init; }
            public uint Width { get; init; }
            public uint Height { get; init; }
            private int _returned;

            public void ReturnBuffer()
            {
                if (Interlocked.Exchange(ref _returned, 1) == 0 && Buffer.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(Buffer);
                }
            }
        }

        private sealed class PipelinedDecodeCallback : IBlackmagicRawCallback
        {
            private readonly BlackmagicRawResolutionScale _scale;
            public ConcurrentDictionary<ulong, PipelinedFrame> CompletedFrames { get; } = new();
            public ManualResetEventSlim FrameArrivedEvent { get; } = new(false);
            public volatile bool IsShuttingDown;
            public volatile bool HasFatalError;
            public string FatalErrorMessage { get; private set; } = string.Empty;

            public PipelinedDecodeCallback(BlackmagicRawResolutionScale scale, int maxInFlight)
            {
                _scale = scale;
                _ = maxInFlight;
            }

            private void SafeSignalFrameEvent()
            {
                try { FrameArrivedEvent.Set(); }
                catch (ObjectDisposedException) { }
            }

            public void ReadComplete(IBlackmagicRawJob job, int result, IBlackmagicRawFrame frame)
            {
                try
                {
                    if (IsShuttingDown) return;

                    if (result < 0 || frame == null)
                    {
                        FatalErrorMessage = $"BRAW ReadComplete failed (0x{result:X8}).";
                        HasFatalError = true;
                        SafeSignalFrameEvent();
                        return;
                    }

                    IntPtr slotKey = IntPtr.Zero;
                    job?.GetUserData(out slotKey);

                    frame.SetResolutionScale(_scale);
                    frame.SetResourceFormat(BlackmagicRawResourceFormat.RGBAU8);
                    if (frame.CreateJobDecodeAndProcessFrame(IntPtr.Zero, IntPtr.Zero, out var procJob) >= 0 && procJob != null)
                    {
                        try
                        {
                            procJob.SetUserData(slotKey);
                            if (IsShuttingDown || procJob.Submit() < 0)
                            {
                                FatalErrorMessage = "Submit decode/process job failed.";
                                HasFatalError = true;
                                SafeSignalFrameEvent();
                            }
                        }
                        finally { SafeReleaseCom(procJob); }
                    }
                    else
                    {
                        FatalErrorMessage = "CreateJobDecodeAndProcessFrame failed.";
                        HasFatalError = true;
                        SafeSignalFrameEvent();
                    }
                }
                catch (Exception ex)
                {
                    FatalErrorMessage = ex.Message;
                    HasFatalError = true;
                    SafeSignalFrameEvent();
                }
                finally
                {
                    SafeReleaseCom(frame);
                    SafeReleaseCom(job);
                }
            }

            public void ProcessComplete(IBlackmagicRawJob job, int result, IBlackmagicRawProcessedImage processedImage)
            {
                try
                {
                    if (IsShuttingDown) return;

                    if (result < 0 || processedImage == null)
                    {
                        FatalErrorMessage = $"BRAW ProcessComplete failed (0x{result:X8}).";
                        HasFatalError = true;
                        SafeSignalFrameEvent();
                        return;
                    }

                    IntPtr slotKey = IntPtr.Zero;
                    job?.GetUserData(out slotKey);
                    ulong key = (ulong)(long)slotKey;

                    processedImage.GetWidth(out uint w);
                    processedImage.GetHeight(out uint h);
                    processedImage.GetResourceSizeBytes(out uint sizeBytes);
                    processedImage.GetResource(out IntPtr resPtr);

                    long expectedRgbaBytes = (long)w * h * 4L;
                    long clampedLen = Math.Min((long)sizeBytes, expectedRgbaBytes);

                    if (resPtr != IntPtr.Zero && clampedLen > 0 && clampedLen <= int.MaxValue && w > 0 && h > 0)
                    {
                        int copyLen = (int)clampedLen;
                        byte[] pooled = ArrayPool<byte>.Shared.Rent(copyLen);
                        Marshal.Copy(resPtr, pooled, 0, copyLen);
                        if (IsShuttingDown)
                        {
                            ArrayPool<byte>.Shared.Return(pooled);
                            return;
                        }
                        CompletedFrames[key] = new PipelinedFrame
                        {
                            Buffer = pooled,
                            Length = copyLen,
                            Width = w,
                            Height = h
                        };
                        SafeSignalFrameEvent();
                    }
                    else
                    {
                        FatalErrorMessage = $"BRAW ProcessComplete returned empty/oversized image buffer for frame {key}.";
                        HasFatalError = true;
                        SafeSignalFrameEvent();
                    }
                }
                catch (Exception ex)
                {
                    FatalErrorMessage = ex.Message;
                    HasFatalError = true;
                    SafeSignalFrameEvent();
                }
                finally
                {
                    SafeReleaseCom(processedImage);
                    SafeReleaseCom(job);
                }
            }

            public void DisposeAllPending()
            {
                IsShuttingDown = true;
                foreach (var kv in CompletedFrames) kv.Value.ReturnBuffer();
                CompletedFrames.Clear();
                try { FrameArrivedEvent.Dispose(); } catch { }
            }

            public void ReadAudioComplete(IBlackmagicRawJob job, int result, IntPtr audioBuffer) => SafeReleaseCom(job);
            public void DecodeComplete(IBlackmagicRawJob job, int result) => SafeReleaseCom(job);
            public void TrimProgress(IBlackmagicRawJob job, float progress) { }
            public void TrimComplete(IBlackmagicRawJob job, int result) => SafeReleaseCom(job);
            public void SidecarMetadataParseWarning(IBlackmagicRawClip clip, string fileName, uint lineNumber, string info) { }
            public void SidecarMetadataParseError(IBlackmagicRawClip clip, string fileName, uint lineNumber, string info) { }
            public void PreparePipelineComplete(IntPtr userData, int result) { }
        }

        [ComImport, Guid("ACE9078F-ABA0-4B26-A954-EDA108DADA5A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawConfigurationEx
        {
            [PreserveSig] int GetResourceManager(out IntPtr resourceManager);
            [PreserveSig] int SetResourceManager(IntPtr resourceManager);
            [PreserveSig] int GetInstructionSet(out uint instructionSet);
            [PreserveSig] int SetInstructionSet(uint instructionSet);
            [PreserveSig] int GetSizeLimit(out uint sizeLimit, out uint sizeLimitWidth, out uint sizeLimitHeight);
            [PreserveSig] int SetSizeLimit(uint sizeLimit, uint sizeLimitWidth, uint sizeLimitHeight);
        }

        [ComImport, Guid("1069F99C-A4E2-415A-91C4-5E0CE0C6AF77"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawReadJobHints
        {
            [PreserveSig] int SetReaderResolutionScale(BlackmagicRawResolutionScale readerResolutionScale);
        }

        // =========================================================================
        // EXACT COM INTERFACE DECLARATIONS FROM BlackmagicRawAPI.idl (SDK 2026)
        // =========================================================================

        [ComImport, Guid("78DEEB84-98C9-434A-B7E5-7AACC2988399"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawFactory
        {
            [PreserveSig] int CreateCodec(out IBlackmagicRaw codec);
            [PreserveSig] int CreatePipelineIterator(uint interop, out IntPtr pipelineIterator);
            [PreserveSig] int CreatePipelineDeviceIterator(BlackmagicRawPipeline pipeline, uint interop, out IntPtr deviceIterator);
            [PreserveSig] int CreateClipGeometry(out IntPtr geometry);
        }

        [ComImport, Guid("C25C15E2-D1D0-4743-9EA8-F21F69751AF3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRaw
        {
            [PreserveSig] int OpenClip([MarshalAs(UnmanagedType.BStr)] string filePath, out IBlackmagicRawClip clip);
            [PreserveSig] int OpenClipWithGeometry([MarshalAs(UnmanagedType.BStr)] string filePath, IntPtr geometry, out IBlackmagicRawClip clip);
            [PreserveSig] int OpenClipFromFile(IntPtr brawFile, out IBlackmagicRawClip clip);
            [PreserveSig] int OpenClipFromFileWithGeometry(IntPtr brawFile, IntPtr geometry, out IBlackmagicRawClip clip);
            [PreserveSig] int SetCallback(IBlackmagicRawCallback callback);
            [PreserveSig] int PreparePipeline(BlackmagicRawPipeline pipeline, IntPtr pipelineContext, IntPtr pipelineCommandQueue, IntPtr userData);
            [PreserveSig] int PreparePipelineForDevice(IntPtr pipelineDevice, IntPtr userData);
            [PreserveSig] int FlushJobs();
        }

        [ComImport, Guid("267E9866-FB40-4BFB-8BF8-96EA3F7DA36E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawConfiguration
        {
            [PreserveSig] int SetPipeline(BlackmagicRawPipeline pipeline, IntPtr pipelineContext, IntPtr pipelineCommandQueue);
            [PreserveSig] int GetPipeline(out BlackmagicRawPipeline pipeline, out IntPtr pipelineContextOut, out IntPtr pipelineCommandQueueOut);
            [PreserveSig] int IsPipelineSupported(BlackmagicRawPipeline pipeline, [MarshalAs(UnmanagedType.Bool)] out bool pipelineSupported);
            [PreserveSig] int SetCPUThreads(uint threadCount);
            [PreserveSig] int GetCPUThreads(out uint threadCount);
            [PreserveSig] int GetMaxCPUThreadCount(out uint threadCount);
            [PreserveSig] int SetWriteMetadataPerFrame([MarshalAs(UnmanagedType.Bool)] bool writePerFrame);
            [PreserveSig] int GetWriteMetadataPerFrame([MarshalAs(UnmanagedType.Bool)] out bool writePerFrame);
            [PreserveSig] int SetFromDevice(IntPtr pipelineDevice);
            [PreserveSig] int GetVersion([MarshalAs(UnmanagedType.BStr)] out string version);
            [PreserveSig] int GetCameraSupportVersion([MarshalAs(UnmanagedType.BStr)] out string version);
        }

        [ComImport, Guid("A2910203-787B-4BF2-A374-B1A459E2D351"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawClip
        {
            [PreserveSig] int GetWidth(out uint width);
            [PreserveSig] int GetHeight(out uint height);
            [PreserveSig] int GetFrameRate(out float frameRate);
            [PreserveSig] int GetFrameCount(out ulong frameCount);
            [PreserveSig] int GetTimecodeForFrame(ulong frameIndex, [MarshalAs(UnmanagedType.BStr)] out string timecode);
            [PreserveSig] int GetMetadataIterator(out IntPtr iterator);
            [PreserveSig] int GetMetadata([MarshalAs(UnmanagedType.BStr)] string key, [MarshalAs(UnmanagedType.Struct)] out object value);
            [PreserveSig] int SetMetadata([MarshalAs(UnmanagedType.BStr)] string key, [MarshalAs(UnmanagedType.Struct)] ref object value);
            [PreserveSig] int GetCameraType([MarshalAs(UnmanagedType.BStr)] out string cameraType);
            [PreserveSig] int CloneClipProcessingAttributes(out IntPtr clipProcessingAttributes);
            [PreserveSig] int GetMulticardFileCount(out uint multicardFileCount);
            [PreserveSig] int IsMulticardFilePresent(uint index, [MarshalAs(UnmanagedType.Bool)] out bool isMulticardFilePresent);
            [PreserveSig] int GetSidecarFileAttached([MarshalAs(UnmanagedType.Bool)] out bool isSidecarFileAttached);
            [PreserveSig] int SaveSidecarFile();
            [PreserveSig] int ReloadSidecarFile();
            [PreserveSig] int CreateJobReadFrame(ulong frameIndex, out IBlackmagicRawJob job);
            [PreserveSig] int CreateJobReadAudio(ulong sampleIndex, ulong maxSampleCount, out IBlackmagicRawJob job);
            [PreserveSig] int CreateJobTrim([MarshalAs(UnmanagedType.BStr)] string filePath, ulong frameIndex, ulong frameCount, IntPtr clipAttrs, IntPtr frameAttrs, out IBlackmagicRawJob job);
            [PreserveSig] int CreateJobTrimToFile(IntPtr destinationFile, ulong frameIndex, ulong frameCount, IntPtr clipAttrs, IntPtr frameAttrs, out IBlackmagicRawJob job);
            [PreserveSig] int CloneWithGeometry(IntPtr geometry, out IBlackmagicRawClip clip);
        }

        [ComImport, Guid("76D4ACED-E0D6-45BB-B547-56B7435B2A1D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawClipAudio
        {
            [PreserveSig] int GetAudioFormat(out BlackmagicRawAudioFormat format);
            [PreserveSig] int GetAudioBitDepth(out uint bitDepth);
            [PreserveSig] int GetAudioChannelCount(out uint channelCount);
            [PreserveSig] int GetAudioSampleRate(out uint sampleRate);
            [PreserveSig] int GetAudioSampleCount(out ulong sampleCount);
            [PreserveSig] int GetAudioSamples(long sampleFrameIndex, IntPtr buffer, uint bufferSizeBytes, uint maxSampleCount, out uint samplesRead, out uint bytesRead);
        }

        [ComImport, Guid("A500B253-1808-4EF2-8692-D23C692404EA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawFrame
        {
            [PreserveSig] int GetFrameIndex(out ulong frameIndex);
            [PreserveSig] int GetTimecode([MarshalAs(UnmanagedType.BStr)] out string timecode);
            [PreserveSig] int GetMetadataIterator(out IntPtr iterator);
            [PreserveSig] int GetMetadata([MarshalAs(UnmanagedType.BStr)] string key, [MarshalAs(UnmanagedType.Struct)] out object value);
            [PreserveSig] int SetMetadata([MarshalAs(UnmanagedType.BStr)] string key, [MarshalAs(UnmanagedType.Struct)] ref object value);
            [PreserveSig] int CloneFrameProcessingAttributes(out IntPtr frameProcessingAttributes);
            [PreserveSig] int SetResolutionScale(BlackmagicRawResolutionScale resolutionScale);
            [PreserveSig] int GetResolutionScale(out BlackmagicRawResolutionScale resolutionScale);
            [PreserveSig] int SetResourceFormat(BlackmagicRawResourceFormat resourceFormat);
            [PreserveSig] int GetResourceFormat(out BlackmagicRawResourceFormat resourceFormat);
            [PreserveSig] int GetSensorRate(out float sensorRate);
            [PreserveSig] int CreateJobDecodeAndProcessFrame(IntPtr clipProcessingAttributes, IntPtr frameProcessingAttributes, out IBlackmagicRawJob job);
        }

        [ComImport, Guid("D87A0F72-A883-42BB-8488-0089411C5035"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawProcessedImage
        {
            [PreserveSig] int GetWidth(out uint width);
            [PreserveSig] int GetHeight(out uint height);
            [PreserveSig] int GetResource(out IntPtr resource);
            [PreserveSig] int GetResourceType(out BlackmagicRawResourceType type);
            [PreserveSig] int GetResourceFormat(out BlackmagicRawResourceFormat format);
            [PreserveSig] int GetResourceSizeBytes(out uint sizeBytes);
            [PreserveSig] int GetResourceContextAndCommandQueue(out IntPtr context, out IntPtr commandQueue);
        }

        [ComImport, Guid("34C05ACF-7118-45EA-8B71-887E0515395D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawJob
        {
            [PreserveSig] int Submit();
            [PreserveSig] int Abort();
            [PreserveSig] int SetUserData(IntPtr userData);
            [PreserveSig] int GetUserData(out IntPtr userData);
        }

        [ComImport, Guid("E9F98FAC-33DB-4A65-BB94-8A82B027AED0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IBlackmagicRawCallback
        {
            [PreserveSig] void ReadComplete(IBlackmagicRawJob job, int result, IBlackmagicRawFrame frame);
            [PreserveSig] void ReadAudioComplete(IBlackmagicRawJob job, int result, IntPtr audioBuffer);
            [PreserveSig] void DecodeComplete(IBlackmagicRawJob job, int result);
            [PreserveSig] void ProcessComplete(IBlackmagicRawJob job, int result, IBlackmagicRawProcessedImage processedImage);
            [PreserveSig] void TrimProgress(IBlackmagicRawJob job, float progress);
            [PreserveSig] void TrimComplete(IBlackmagicRawJob job, int result);
            [PreserveSig] void SidecarMetadataParseWarning(IBlackmagicRawClip clip, [MarshalAs(UnmanagedType.BStr)] string fileName, uint lineNumber, [MarshalAs(UnmanagedType.BStr)] string info);
            [PreserveSig] void SidecarMetadataParseError(IBlackmagicRawClip clip, [MarshalAs(UnmanagedType.BStr)] string fileName, uint lineNumber, [MarshalAs(UnmanagedType.BStr)] string info);
            [PreserveSig] void PreparePipelineComplete(IntPtr userData, int result);
        }
    }
}
