using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FilmrauschDITSuite.IO.Media
{
    /// <summary>
    /// Fast local NVMe/system-drive cache for 4-frame video contact strips and probed metadata.
    /// Stored in %LOCALAPPDATA%\FilmrauschDITSuite\MediaCache\ and keyed by content hash (xxHash64)
    /// or file size + mtime so Daily PDF exports run in ~1–2 seconds instead of re-decoding every clip.
    /// </summary>
    public sealed class MediaCacheService
    {
        private readonly string _cacheDir;

        public MediaCacheService()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _cacheDir = Path.Combine(localAppData, "FilmrauschDITSuite", "MediaCache");
            Directory.CreateDirectory(_cacheDir);
        }

        public string ComputeCacheKey(string filePath, string? knownContentHash = null)
        {
            if (!string.IsNullOrWhiteSpace(knownContentHash) && knownContentHash.Length >= 8 && knownContentHash.Length <= 256)
            {
                // Always hash arbitrary caller/MHL hash strings with SHA-256 so fixed-length 24-hex-char keys
                // never exceed MAX_PATH or collide when truncated!
                byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(knownContentHash.Trim().ToLowerInvariant()));
                return "h_" + Convert.ToHexString(digest.AsSpan(0, 16)).ToLowerInvariant();
            }

            try
            {
                var fi = new FileInfo(filePath);
                string sig = $"{fi.Name.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sig));
                return "f_" + Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant();
            }
            catch
            {
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(filePath.ToLowerInvariant()));
                return "p_" + Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant();
            }
        }

        public VideoClipMetadata? GetOrProbeMetadata(string filePath, string? knownContentHash, MediaProbeService probe)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

            string key = ComputeCacheKey(filePath, knownContentHash);
            string metaPath = Path.Combine(_cacheDir, key + ".meta.json");

            try
            {
                if (File.Exists(metaPath))
                {
                    var cached = JsonSerializer.Deserialize<VideoClipMetadata>(File.ReadAllText(metaPath));
                    if (cached != null) return cached;
                }
            }
            catch { }

            var fresh = probe.ProbeVideoMetadata(filePath);
            if (fresh != null)
            {
                try
                {
                    string tmp = metaPath + $".{Guid.NewGuid():N}.tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(fresh));
                    File.Move(tmp, metaPath, overwrite: true);
                }
                catch { }
            }
            return fresh;
        }

        public string? GetOrCreateFourFrameStrip(string filePath, string? knownContentHash, double durationSeconds, MediaProbeService probe)
            => GetOrCreateContactStrip(filePath, knownContentHash, durationSeconds, probe, 4);

        public string? GetOrCreateContactStrip(string filePath, string? knownContentHash, double durationSeconds, MediaProbeService probe, int frameCount = 4)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

            int count = Math.Clamp(frameCount, 1, 12);
            string key = ComputeCacheKey(filePath, knownContentHash);
            string pngPath = count == 4
                ? Path.Combine(_cacheDir, key + ".png")
                : Path.Combine(_cacheDir, $"{key}_n{count}.png");

            try
            {
                if (File.Exists(pngPath) && new FileInfo(pngPath).Length > 0)
                {
                    return pngPath;
                }
            }
            catch { }

            string tmpPng = Path.Combine(_cacheDir, $"{key}_n{count}_{Guid.NewGuid():N}.tmp.png");
            try
            {
                if (probe.TryExtractContactStrip(filePath, durationSeconds, tmpPng, count) &&
                    File.Exists(tmpPng) && new FileInfo(tmpPng).Length > 0)
                {
                    File.Move(tmpPng, pngPath, overwrite: true);
                    return pngPath;
                }
            }
            catch { }
            finally
            {
                try { if (File.Exists(tmpPng)) File.Delete(tmpPng); } catch { }
            }

            return null;
        }

        /// <summary>
        /// Pre-warms video metadata and 4-frame contact strips on the local system drive
        /// right after an Offload or Sync completes, using bounded parallelism so the workstation stays responsive.
        /// </summary>
        public Task PreWarmClipsAsync(
            IEnumerable<(string FilePath, string? ContentHash)> clips,
            MediaProbeService probe,
            CancellationToken ct = default)
        {
            return Task.Run(() =>
            {
                var opts = new ParallelOptions
                {
                    MaxDegreeOfParallelism = 3,
                    CancellationToken = ct
                };
                try
                {
                    Parallel.ForEach(clips, opts, item =>
                    {
                        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath))
                            return;

                        var meta = GetOrProbeMetadata(item.FilePath, item.ContentHash, probe);
                        double dur = meta?.DurationSeconds ?? 0;
                        GetOrCreateFourFrameStrip(item.FilePath, item.ContentHash, dur, probe);
                    });
                }
                catch (OperationCanceledException) { }
                catch { }
            }, ct);
        }
    }
}
