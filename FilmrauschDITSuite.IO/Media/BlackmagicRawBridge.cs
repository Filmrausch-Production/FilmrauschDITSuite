using System;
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
        /// Decodes 4 evenly-spaced frames (10%, 35%, 65%, 90%) from a .braw clip using BlackmagicRawAPI.dll
        /// and stitches them into a 1280x180 4-frame contact strip PNG via ffmpeg.
        /// </summary>
        public static bool TryExtractFourFrameStrip(string brawPath, string outputPngPath, string ffmpegPath)
        {
            if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(brawPath)) return false;

            IBlackmagicRawFactory? factory = null;
            IBlackmagicRaw? codec = null;
            IBlackmagicRawClip? clip = null;
            string tempDir = Path.Combine(Path.GetTempPath(), $"fr_braw_strip_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                factory = CreateFactory();
                if (factory == null) return false;
                if (factory.CreateCodec(out codec) < 0 || codec == null) return false;

                ConfigureCpuPipeline(codec);

                var callback = new SingleFrameCallback(BlackmagicRawResolutionScale.Quarter);
                if (codec.SetCallback(callback) < 0) return false;
                if (codec.OpenClip(brawPath, out clip) < 0 || clip == null) return false;

                clip.GetFrameCount(out ulong frameCount);
                if (frameCount == 0) return false;

                double[] fractions = { 0.10, 0.35, 0.65, 0.90 };
                var framePngs = new string[4];

                for (int i = 0; i < 4; i++)
                {
                    ulong idx = frameCount > 1
                        ? (ulong)Math.Clamp((long)Math.Round((frameCount - 1) * fractions[i]), 0, (long)(frameCount - 1))
                        : 0;

                    callback.Reset();
                    if (clip.CreateJobReadFrame(idx, out var readJob) < 0 || readJob == null)
                        return false;
                    try
                    {
                        if (readJob.Submit() < 0) return false;
                    }
                    finally
                    {
                        SafeReleaseCom(readJob);
                    }

                    codec.FlushJobs();
                    if (callback.LastRgbaBytes == null || callback.LastWidth == 0 || callback.LastHeight == 0)
                        return false;

                    framePngs[i] = Path.Combine(tempDir, $"f{i}.png");
                    if (!EncodeRgbaFrameToScaledPng(ffmpegPath, callback.LastRgbaBytes, callback.LastWidth, callback.LastHeight, framePngs[i]))
                        return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(outputPngPath)!);
                var stitchPsi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                stitchPsi.ArgumentList.Add("-y");
                stitchPsi.ArgumentList.Add("-nostdin");
                stitchPsi.ArgumentList.Add("-v");
                stitchPsi.ArgumentList.Add("error");
                foreach (var fp in framePngs)
                {
                    stitchPsi.ArgumentList.Add("-i");
                    stitchPsi.ArgumentList.Add(fp);
                }
                stitchPsi.ArgumentList.Add("-filter_complex");
                stitchPsi.ArgumentList.Add("hstack=inputs=4,format=rgb24");
                stitchPsi.ArgumentList.Add(outputPngPath);

                using var stitchProc = Process.Start(stitchPsi);
                if (stitchProc == null) return false;
                stitchProc.BeginErrorReadLine();
                if (!stitchProc.WaitForExit(10000))
                {
                    try { stitchProc.Kill(); } catch { }
                    return false;
                }

                return File.Exists(outputPngPath) && new FileInfo(outputPngPath).Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                SafeReleaseCom(clip);
                SafeReleaseCom(codec);
                SafeReleaseCom(factory);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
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
        /// Decodes every frame of a .braw clip sequentially in RGBAU8 and invokes <paramref name="onFrameRgba"/>
        /// so ProxyTranscodeEngine can pipe raw RGBA frames directly into ffmpeg's stdin.
        /// </summary>
        public static bool DecodeAllFramesSequential(
            string brawPath,
            BlackmagicRawResolutionScale scale,
            Func<byte[], uint, uint, ulong, ulong, bool> onFrameRgba,
            CancellationToken ct,
            out string errorMessage)
        {
            IBlackmagicRawFactory? factory = null;
            IBlackmagicRaw? codec = null;
            IBlackmagicRawClip? clip = null;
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

                ConfigureCpuPipeline(codec);

                var callback = new SingleFrameCallback(scale);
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

                for (ulong idx = 0; idx < frameCount; idx++)
                {
                    ct.ThrowIfCancellationRequested();

                    callback.Reset();
                    if (clip.CreateJobReadFrame(idx, out var readJob) < 0 || readJob == null)
                    {
                        errorMessage = $"Failed to create read job for frame {idx}.";
                        return false;
                    }
                    try
                    {
                        if (readJob.Submit() < 0)
                        {
                            errorMessage = $"Failed to submit read job for frame {idx}.";
                            return false;
                        }
                    }
                    finally
                    {
                        SafeReleaseCom(readJob);
                    }

                    codec.FlushJobs();
                    if (callback.LastRgbaBytes == null || callback.LastWidth == 0 || callback.LastHeight == 0)
                    {
                        errorMessage = $"Decode failed on frame {idx}.";
                        return false;
                    }

                    if (!onFrameRgba(callback.LastRgbaBytes, callback.LastWidth, callback.LastHeight, idx, frameCount))
                    {
                        errorMessage = "Frame consumer stopped early.";
                        return false;
                    }
                }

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
                SafeReleaseCom(clip);
                SafeReleaseCom(codec);
                SafeReleaseCom(factory);
            }
        }

        private static void ConfigureCpuPipeline(IBlackmagicRaw codec)
        {
            try
            {
                if (codec is IBlackmagicRawConfiguration cfg)
                {
                    cfg.SetPipeline(BlackmagicRawPipeline.CPU, IntPtr.Zero, IntPtr.Zero);
                    cfg.SetCPUThreads(0); // 0 = auto optimal threads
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

        private sealed class SingleFrameCallback : IBlackmagicRawCallback
        {
            private readonly BlackmagicRawResolutionScale _scale;

            public byte[]? LastRgbaBytes { get; private set; }
            public uint LastWidth { get; private set; }
            public uint LastHeight { get; private set; }

            public SingleFrameCallback(BlackmagicRawResolutionScale scale) => _scale = scale;

            public void Reset()
            {
                LastRgbaBytes = null;
                LastWidth = 0;
                LastHeight = 0;
            }

            public void ReadComplete(IBlackmagicRawJob job, int result, IBlackmagicRawFrame frame)
            {
                if (result < 0 || frame == null) return;
                try
                {
                    frame.SetResolutionScale(_scale);
                    frame.SetResourceFormat(BlackmagicRawResourceFormat.RGBAU8);
                    if (frame.CreateJobDecodeAndProcessFrame(IntPtr.Zero, IntPtr.Zero, out var procJob) >= 0 && procJob != null)
                    {
                        try { procJob.Submit(); }
                        finally { SafeReleaseCom(procJob); }
                    }
                }
                catch { }
            }

            public void ProcessComplete(IBlackmagicRawJob job, int result, IBlackmagicRawProcessedImage processedImage)
            {
                if (result < 0 || processedImage == null) return;
                try
                {
                    processedImage.GetWidth(out uint w);
                    processedImage.GetHeight(out uint h);
                    processedImage.GetResourceSizeBytes(out uint sizeBytes);
                    processedImage.GetResource(out IntPtr resPtr);

                    if (resPtr != IntPtr.Zero && sizeBytes > 0 && w > 0 && h > 0)
                    {
                        uint expected = w * h * 4;
                        uint copyLen = Math.Min(sizeBytes, expected);
                        var buf = new byte[copyLen];
                        Marshal.Copy(resPtr, buf, 0, (int)copyLen);
                        LastWidth = w;
                        LastHeight = h;
                        LastRgbaBytes = buf;
                    }
                }
                catch { }
            }

            public void ReadAudioComplete(IBlackmagicRawJob job, int result, IntPtr audioBuffer) { }
            public void DecodeComplete(IBlackmagicRawJob job, int result) { }
            public void TrimProgress(IBlackmagicRawJob job, float progress) { }
            public void TrimComplete(IBlackmagicRawJob job, int result) { }
            public void SidecarMetadataParseWarning(IBlackmagicRawClip clip, string fileName, uint lineNumber, string info) { }
            public void SidecarMetadataParseError(IBlackmagicRawClip clip, string fileName, uint lineNumber, string info) { }
            public void PreparePipelineComplete(IntPtr userData, int result) { }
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
