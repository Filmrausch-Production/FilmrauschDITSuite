using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FilmrauschDITSuite.IO.Media
{
    public sealed class VideoClipMetadata
    {
        public double? BitrateMbps { get; init; }
        public string Framerate { get; init; } = string.Empty;
        public string TimeCode { get; init; } = "00:00:00:00";
        public string Dimensions { get; init; } = string.Empty;
        public string Codec { get; init; } = string.Empty;
        public string Duration { get; init; } = string.Empty;
        public double DurationSeconds { get; init; }
    }

    /// <summary>
    /// Shared ffprobe/ffmpeg wrapper powering both Smart Bitrate Sync classification
    /// and 4-frame contact-sheet Daily PDF Reports. Fails safely if ffmpeg is not installed.
    /// </summary>
    public sealed class MediaProbeService
    {
        private readonly string? _ffprobePath;
        private readonly string? _ffmpegPath;

        public bool IsFfprobeAvailable => !string.IsNullOrEmpty(_ffprobePath);
        public bool IsFfmpegAvailable => !string.IsNullOrEmpty(_ffmpegPath);

        public MediaProbeService()
        {
            _ffprobePath = LocateExecutable("ffprobe.exe", "ffprobe");
            _ffmpegPath = LocateExecutable("ffmpeg.exe", "ffmpeg");
        }

        public double? ProbeBitrateMbps(string filePath)
            => ProbeVideoMetadata(filePath)?.BitrateMbps;

        public VideoClipMetadata? ProbeVideoMetadata(string filePath)
        {
            if (!File.Exists(filePath))
                return null;

            if (OperatingSystem.IsWindows() &&
                Path.GetExtension(filePath).Equals(".braw", StringComparison.OrdinalIgnoreCase) &&
                BlackmagicRawBridge.IsAvailable)
            {
                var brawMeta = BlackmagicRawBridge.ProbeMetadata(filePath);
                if (brawMeta != null) return brawMeta;
            }

            if (string.IsNullOrEmpty(_ffprobePath))
                return null;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = _ffprobePath,
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-v");
                psi.ArgumentList.Add("quiet");
                psi.ArgumentList.Add("-print_format");
                psi.ArgumentList.Add("json");
                psi.ArgumentList.Add("-show_format");
                psi.ArgumentList.Add("-show_streams");
                psi.ArgumentList.Add(filePath);

                using var proc = Process.Start(psi);
                if (proc == null) return null;
                ChildProcessJobTracker.Attach(proc);

                // Drain stderr asynchronously so verbose QuickTime/ProRes metadata never deadlocks the pipe
                proc.BeginErrorReadLine();
                string json = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(10000) || proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
                {
                    try { proc.Kill(); } catch { }
                    return null;
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                double? bitrateMbps = null;
                double durationSec = 0;
                string timecode = "00:00:00:00";
                string codec = string.Empty;
                string dimensions = string.Empty;
                string fps = string.Empty;

                if (root.TryGetProperty("format", out var formatEl))
                {
                    if (formatEl.TryGetProperty("bit_rate", out var brEl) &&
                        double.TryParse(brEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double bps) &&
                        bps > 0)
                    {
                        bitrateMbps = bps / 1_000_000.0;
                    }

                    if (formatEl.TryGetProperty("duration", out var durEl) &&
                        double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dSec) &&
                        dSec > 0)
                    {
                        durationSec = dSec;
                    }

                    if (formatEl.TryGetProperty("tags", out var fmtTags) &&
                        TryGetTagIgnoreCase(fmtTags, "timecode", out string tc))
                    {
                        timecode = tc;
                    }
                }

                if (root.TryGetProperty("streams", out var streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var stream in streamsEl.EnumerateArray())
                    {
                        string? codecType = stream.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                        if (string.Equals(codecType, "video", StringComparison.OrdinalIgnoreCase))
                        {
                            if (stream.TryGetProperty("codec_name", out var cn)) codec = cn.GetString() ?? string.Empty;
                            if (stream.TryGetProperty("width", out var w) && stream.TryGetProperty("height", out var h))
                            {
                                dimensions = $"{w.GetInt32()} x {h.GetInt32()}";
                            }
                            if (stream.TryGetProperty("r_frame_rate", out var frEl))
                            {
                                fps = ParseFrameRate(frEl.GetString());
                            }
                            if (!bitrateMbps.HasValue && stream.TryGetProperty("bit_rate", out var sbr) &&
                                double.TryParse(sbr.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sbps) &&
                                sbps > 0)
                            {
                                bitrateMbps = sbps / 1_000_000.0;
                            }
                            if (timecode == "00:00:00:00" && stream.TryGetProperty("tags", out var stTags) &&
                                TryGetTagIgnoreCase(stTags, "timecode", out string stc))
                            {
                                timecode = stc;
                            }
                            break;
                        }
                    }
                }

                string durationFormatted = durationSec > 0
                    ? TimeSpan.FromSeconds(durationSec).ToString(@"hh\:mm\:ss\:fff")
                    : string.Empty;

                return new VideoClipMetadata
                {
                    BitrateMbps = bitrateMbps,
                    Framerate = fps,
                    TimeCode = timecode,
                    Dimensions = dimensions,
                    Codec = codec,
                    Duration = durationFormatted,
                    DurationSeconds = durationSec
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Computes normalized sampling positions in [0, 1] for an N-frame contact strip.
        /// Preserves the classic 4-still positions (10%, 35%, 65%, 90%) when frameCount == 4.
        /// </summary>
        public static double[] ComputeStripFractions(int frameCount)
        {
            int n = Math.Clamp(frameCount, 1, 12);
            if (n == 1) return new[] { 0.50 };
            if (n == 4) return new[] { 0.10, 0.35, 0.65, 0.90 };

            var fractions = new double[n];
            for (int i = 0; i < n; i++)
                fractions[i] = 0.08 + (0.84 * i) / (n - 1);
            return fractions;
        }

        /// <summary>
        /// Extracts a 4-frame horizontal filmstrip PNG (sampled at 10%, 35%, 65%, 90% of clip duration).
        /// </summary>
        public bool TryExtractFourFrameStrip(string videoPath, double durationSeconds, string outputPngPath)
            => TryExtractContactStrip(videoPath, durationSeconds, outputPngPath, 4);

        /// <summary>
        /// Extracts an N-frame horizontal filmstrip PNG (1..12 stills) matching ShotPut Pro's contact-sheet PDF style.
        /// Explicitly converts 10-bit/12-bit ProRes (yuv422p10le / yuva444p10le / DNxHR) to 8-bit rgb24 PNG
        /// and drains stderr asynchronously so verbose QuickTime metadata never deadlocks ffmpeg.
        /// </summary>
        public bool TryExtractContactStrip(string videoPath, double durationSeconds, string outputPngPath, int frameCount = 4)
        {
            if (string.IsNullOrEmpty(_ffmpegPath) || !File.Exists(videoPath))
                return false;

            int count = Math.Clamp(frameCount, 1, 12);

            if (OperatingSystem.IsWindows() &&
                Path.GetExtension(videoPath).Equals(".braw", StringComparison.OrdinalIgnoreCase) &&
                BlackmagicRawBridge.IsAvailable)
            {
                return BlackmagicRawBridge.TryExtractContactStrip(videoPath, outputPngPath, _ffmpegPath, count);
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outputPngPath)!);

                double safeDuration = durationSeconds > 0.05 ? durationSeconds : 0.0;
                double[] fractions = ComputeStripFractions(count);

                // Single-pass ffmpeg extraction: N fast input seeks + scale/pad + hstack in ONE process launch!
                var psi = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-v");
                psi.ArgumentList.Add("error");

                for (int i = 0; i < count; i++)
                {
                    double ts = safeDuration > 0.2 ? Math.Max(0, safeDuration * fractions[i]) : 0.0;
                    if (ts > 0.01)
                    {
                        psi.ArgumentList.Add("-ss");
                        psi.ArgumentList.Add(ts.ToString("F2", CultureInfo.InvariantCulture));
                    }
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(videoPath);
                }

                const string scalePad = "scale=320:180:force_original_aspect_ratio=decrease,pad=320:180:(ow-iw)/2:(oh-ih)/2:black";
                psi.ArgumentList.Add("-filter_complex");
                if (count == 1)
                {
                    psi.ArgumentList.Add($"[0:v:0]{scalePad},format=rgb24");
                }
                else
                {
                    var fc = new System.Text.StringBuilder();
                    for (int i = 0; i < count; i++)
                        fc.Append($"[{i}:v:0]{scalePad}[v{i}];");
                    for (int i = 0; i < count; i++)
                        fc.Append($"[v{i}]");
                    fc.Append($"hstack=inputs={count},format=rgb24");
                    psi.ArgumentList.Add(fc.ToString());
                }
                psi.ArgumentList.Add("-frames:v");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-an");
                psi.ArgumentList.Add("-sn");
                psi.ArgumentList.Add("-dn");
                psi.ArgumentList.Add(outputPngPath);

                using var proc = Process.Start(psi);
                if (proc == null) return false;
                ChildProcessJobTracker.Attach(proc);
                proc.BeginErrorReadLine();
                if (!proc.WaitForExit(20000))
                {
                    try { proc.Kill(); } catch { }
                    return false;
                }
                return File.Exists(outputPngPath) && new FileInfo(outputPngPath).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryGetTagIgnoreCase(JsonElement tagsObj, string key, out string value)
        {
            value = string.Empty;
            if (tagsObj.ValueKind != JsonValueKind.Object) return false;
            foreach (var prop in tagsObj.EnumerateObject())
            {
                if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    value = prop.Value.GetString() ?? string.Empty;
                    return !string.IsNullOrWhiteSpace(value);
                }
            }
            return false;
        }

        private static string ParseFrameRate(string? rawFraction)
        {
            if (string.IsNullOrWhiteSpace(rawFraction)) return string.Empty;
            var parts = rawFraction.Split('/');
            if (parts.Length == 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                den > 0)
            {
                return (num / den).ToString("0.###", CultureInfo.InvariantCulture);
            }
            return rawFraction;
        }

        private static string? LocateExecutable(string windowsName, string unixName)
        {
            string exeName = OperatingSystem.IsWindows() ? windowsName : unixName;
            string[] localCandidates =
            {
                Path.Combine(AppContext.BaseDirectory, exeName),
                Path.Combine(AppContext.BaseDirectory, "ffmpeg", exeName),
                Path.Combine(AppContext.BaseDirectory, "tools", exeName)
            };

            foreach (var candidate in localCandidates)
            {
                if (File.Exists(candidate)) return candidate;
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string full = Path.Combine(dir.Trim(), exeName);
                        if (File.Exists(full)) return full;
                    }
                    catch { }
                }
            }

            return null;
        }
    }
}
