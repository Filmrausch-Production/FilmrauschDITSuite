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
        /// Extracts a 4-frame horizontal filmstrip PNG (sampled at 10%, 35%, 65%, 90% of clip duration)
        /// matching ShotPut Pro's contact-sheet PDF style.
        /// Explicitly converts 10-bit/12-bit ProRes (yuv422p10le / yuva444p10le / DNxHR) to 8-bit rgb24 PNG
        /// and drains stderr asynchronously so verbose QuickTime metadata never deadlocks ffmpeg.
        /// </summary>
        public bool TryExtractFourFrameStrip(string videoPath, double durationSeconds, string outputPngPath)
        {
            if (string.IsNullOrEmpty(_ffmpegPath) || !File.Exists(videoPath))
                return false;

            if (OperatingSystem.IsWindows() &&
                Path.GetExtension(videoPath).Equals(".braw", StringComparison.OrdinalIgnoreCase) &&
                BlackmagicRawBridge.IsAvailable)
            {
                return BlackmagicRawBridge.TryExtractFourFrameStrip(videoPath, outputPngPath, _ffmpegPath);
            }

            string tempDir = Path.Combine(Path.GetTempPath(), $"fr_strip_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                double safeDuration = durationSeconds > 0.05 ? durationSeconds : 0.0;
                double[] fractions = { 0.10, 0.35, 0.65, 0.90 };
                var framePaths = new string[4];

                for (int i = 0; i < 4; i++)
                {
                    double ts = safeDuration > 0.2 ? Math.Max(0, safeDuration * fractions[i]) : 0.0;
                    framePaths[i] = Path.Combine(tempDir, $"f{i}.png");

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
                    if (ts > 0.01)
                    {
                        psi.ArgumentList.Add("-ss");
                        psi.ArgumentList.Add(ts.ToString("F2", CultureInfo.InvariantCulture));
                    }
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(videoPath);
                    psi.ArgumentList.Add("-map");
                    psi.ArgumentList.Add("0:v:0");
                    psi.ArgumentList.Add("-an");
                    psi.ArgumentList.Add("-sn");
                    psi.ArgumentList.Add("-dn");
                    psi.ArgumentList.Add("-frames:v");
                    psi.ArgumentList.Add("1");
                    psi.ArgumentList.Add("-vf");
                    psi.ArgumentList.Add("scale=320:180:force_original_aspect_ratio=decrease,pad=320:180:(ow-iw)/2:(oh-ih)/2:black,format=rgb24");
                    psi.ArgumentList.Add(framePaths[i]);

                    using var proc = Process.Start(psi);
                    if (proc == null) return false;
                    proc.BeginErrorReadLine();
                    if (!proc.WaitForExit(15000))
                    {
                        try { proc.Kill(); } catch { }
                        return false;
                    }
                    if (!File.Exists(framePaths[i]) || new FileInfo(framePaths[i]).Length == 0)
                        return false;
                }

                // Stitch the 4 frames side-by-side into one horizontal contact strip
                Directory.CreateDirectory(Path.GetDirectoryName(outputPngPath)!);
                var stitchPsi = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                stitchPsi.ArgumentList.Add("-y");
                stitchPsi.ArgumentList.Add("-nostdin");
                stitchPsi.ArgumentList.Add("-v");
                stitchPsi.ArgumentList.Add("error");
                foreach (var fp in framePaths)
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
                try { Directory.Delete(tempDir, recursive: true); } catch { }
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
