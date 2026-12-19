using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Engine;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.Media;

namespace FilmrauschDITSuite.IO.Cloud
{
    public sealed record CloudProgressUpdate(
        long BytesUploaded,
        long TotalBytes,
        double Percentage,
        double SpeedMBps);

    /// <summary>
    /// Independent, bandwidth-throttled background uploader for Proxies, LUTs, Sound Reports,
    /// and Daily PDF Reports supporting Mounted Cloud Folders (Google Drive G:\, Dropbox, NAS)
    /// and S3-Compatible Object Storage (AWS S3, Cloudflare R2, Backblaze B2, Wasabi) via AWS SigV4.
    /// </summary>
    public sealed class CloudDeliveryEngine : IDisposable
    {
        private const int ChunkSize = 256 * 1024; // 256 KB for smooth live bandwidth throttling
        private static readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromHours(6) };
        private readonly MediaProbeService _mediaProbe = new();
        private readonly RcloneService _rclone = new();

        private static readonly HashSet<string> _lutAndSoundExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".cube", ".3dl", ".lut", ".cdl", ".ale", ".edl", ".wav", ".bwf", ".mp3", ".aac", ".flac"
        };

        private static readonly HashSet<string> _reportExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".csv", ".mhl"
        };

        private static readonly HashSet<string> _heavyRawExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".braw", ".r3d", ".ari", ".arx", ".cri", ".crm", ".nev"
        };

        private static readonly HashSet<string> _videoExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mov", ".m4v", ".mxf"
        };

        /// <summary>
        /// Collects eligible lightweight deliverable files (Proxies, LUTs/Sound, Daily PDFs)
        /// from a dropped folder or single file according to the target's content filters.
        /// </summary>
        public List<(string SourceFullPath, string RelativeKey, long SizeBytes)> CollectEligibleFiles(
            string droppedPath,
            CloudDeliveryTarget target,
            double proxyBitrateThresholdMbps = 12.0,
            string? keySubFolder = null)
        {
            var results = new List<(string, string, long)>();
            if (string.IsNullOrWhiteSpace(droppedPath)) return results;

            string prefix = string.IsNullOrWhiteSpace(keySubFolder)
                ? string.Empty
                : keySubFolder.Trim('/', '\\').Replace('\\', '/') + "/";

            if (File.Exists(droppedPath))
            {
                var fi = new FileInfo(droppedPath);
                if ((fi.Attributes & FileAttributes.ReparsePoint) == 0 && fi.Length > 0)
                {
                    results.Add((fi.FullName, prefix + fi.Name, fi.Length));
                }
                return results;
            }

            if (!Directory.Exists(droppedPath)) return results;

            string rootFull = Path.GetFullPath(droppedPath);
            string rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(rootFull));
            var stack = new Stack<string>();
            stack.Push(rootFull);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); }
                catch { continue; }

                foreach (var sd in subDirs)
                {
                    string name = Path.GetFileName(sd);
                    if (string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "CacheClip", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        if ((File.GetAttributes(sd) & FileAttributes.ReparsePoint) == 0)
                            stack.Push(sd);
                    }
                    catch { }
                }

                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir); }
                catch { continue; }

                foreach (var file in files)
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length <= 0) continue;

                        string rel = Path.GetRelativePath(rootFull, file);
                        if (!IsFileEligibleForTarget(file, rel, target, proxyBitrateThresholdMbps)) continue;

                        string normalizedKey = prefix + (string.IsNullOrEmpty(rootName) ? "" : rootName + "/") + rel.Replace('\\', '/');
                        results.Add((fi.FullName, normalizedKey, fi.Length));
                    }
                    catch { }
                }
            }

            return results.OrderBy(r => r.Item2, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool IsFileEligibleForTarget(
            string fullPath,
            string relativePath,
            CloudDeliveryTarget target,
            double proxyBitrateThresholdMbps = 12.0)
        {
            string ext = Path.GetExtension(fullPath);
            if (string.IsNullOrEmpty(ext)) return false;

            // Never accidentally upload cinema RAW camera masters via Cloud Delivery
            if (_heavyRawExts.Contains(ext)) return false;

            if (target.IncludeDailyReports && _reportExts.Contains(ext))
                return true;

            if (target.IncludeLutsAndSound && _lutAndSoundExts.Contains(ext))
                return true;

            if (target.IncludeProxies && _videoExts.Contains(ext))
            {
                string normRel = "/" + relativePath.Replace('\\', '/') + "/";
                string stem = Path.GetFileNameWithoutExtension(fullPath);

                bool isExplicitProxy =
                    normRel.Contains("/proxy/", StringComparison.OrdinalIgnoreCase) ||
                    normRel.Contains("/proxies/", StringComparison.OrdinalIgnoreCase) ||
                    stem.EndsWith("_proxy", StringComparison.OrdinalIgnoreCase) ||
                    stem.EndsWith("-proxy", StringComparison.OrdinalIgnoreCase) ||
                    stem.EndsWith(".proxy", StringComparison.OrdinalIgnoreCase);

                if (isExplicitProxy) return true;

                // Smart Bitrate fallback for ambiguous .mp4/.mov clips
                if (_mediaProbe.IsFfprobeAvailable)
                {
                    double? mbps = _mediaProbe.ProbeBitrateMbps(fullPath);
                    if (mbps.HasValue && mbps.Value <= proxyBitrateThresholdMbps)
                        return true;
                }
            }

            return false;
        }

        public async Task UploadItemAsync(
            CloudUploadItem item,
            CloudDeliveryTarget target,
            Func<double> getMaxSpeedMBps,
            IProgress<CloudProgressUpdate>? progress = null,
            CancellationToken ct = default,
            AsyncPauseGate? pauseGate = null)
        {
            if (!File.Exists(item.SourceFilePath))
                throw new FileNotFoundException($"Source file no longer exists: {item.SourceFilePath}");

            if (target.ProviderType == CloudProviderType.MountedCloudFolder)
            {
                await UploadToMountedFolderAsync(item, target, getMaxSpeedMBps, progress, ct, pauseGate);
            }
            else if (target.ProviderType == CloudProviderType.RcloneDirectCloud)
            {
                if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(ct);
                await _rclone.UploadFileAsync(item, target, getMaxSpeedMBps(), progress, ct);
            }
            else
            {
                await UploadToS3CompatibleAsync(item, target, getMaxSpeedMBps, progress, ct, pauseGate);
            }
        }

        private static async Task UploadToMountedFolderAsync(
            CloudUploadItem item,
            CloudDeliveryTarget target,
            Func<double> getMaxSpeedMBps,
            IProgress<CloudProgressUpdate>? progress,
            CancellationToken ct,
            AsyncPauseGate? pauseGate)
        {
            if (string.IsNullOrWhiteSpace(target.DestinationPath) || !Directory.Exists(target.DestinationPath))
                throw new DirectoryNotFoundException($"Mounted cloud folder is offline or missing: '{target.DestinationPath}'");

            string rootFull = Path.GetFullPath(target.DestinationPath);
            string rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
            string safeRel = item.RelativeTargetKey.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            string destFull = Path.GetFullPath(Path.Combine(rootFull, safeRel));

            if (!destFull.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException($"Blocked path traversal outside cloud destination: {item.RelativeTargetKey}");

            Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
            var srcInfo = new FileInfo(item.SourceFilePath);

            // Fast skip if already uploaded with identical size & timestamp
            if (File.Exists(destFull))
            {
                var dstInfo = new FileInfo(destFull);
                if (dstInfo.Length == srcInfo.Length &&
                    Math.Abs((dstInfo.LastWriteTimeUtc - srcInfo.LastWriteTimeUtc).TotalSeconds) <= 2.1)
                {
                    progress?.Report(new CloudProgressUpdate(srcInfo.Length, srcInfo.Length, 100.0, 0));
                    return;
                }
            }

            string tempPath = destFull + ".cloud-temp";
            bool failed = false;
            var sw = Stopwatch.StartNew();

            try
            {
                byte[] buffer = new byte[ChunkSize];
                long totalBytes = srcInfo.Length;
                long uploaded = 0;

                using (var src = new FileStream(item.SourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSize, FileOptions.Asynchronous))
                {
                    int read;
                    while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                    {
                        if (pauseGate != null) await pauseGate.WaitWhilePausedAsync(ct);

                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                        uploaded += read;

                        await ApplyBandwidthThrottleAsync(uploaded, sw, getMaxSpeedMBps, ct);

                        double elapsed = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                        double speed = (uploaded / 1048576.0) / elapsed;
                        double pct = totalBytes > 0 ? Math.Clamp((double)uploaded / totalBytes * 100.0, 0, 100) : 100.0;
                        progress?.Report(new CloudProgressUpdate(uploaded, totalBytes, pct, speed));
                    }

                    await dst.FlushAsync(ct);
                }

                File.Move(tempPath, destFull, overwrite: true);
                File.SetLastWriteTimeUtc(destFull, srcInfo.LastWriteTimeUtc);
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                if (failed && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private static async Task UploadToS3CompatibleAsync(
            CloudUploadItem item,
            CloudDeliveryTarget target,
            Func<double> getMaxSpeedMBps,
            IProgress<CloudProgressUpdate>? progress,
            CancellationToken ct,
            AsyncPauseGate? pauseGate)
        {
            if (string.IsNullOrWhiteSpace(target.S3EndpointUrl) || string.IsNullOrWhiteSpace(target.S3BucketName))
                throw new InvalidOperationException("S3 Endpoint URL and Bucket Name are required.");
            if (string.IsNullOrWhiteSpace(target.S3AccessKeyId) || string.IsNullOrWhiteSpace(target.S3SecretAccessKey))
                throw new InvalidOperationException("S3 Access Key ID and Secret Access Key are required.");

            string baseEndpoint = target.S3EndpointUrl.Trim().TrimEnd('/');
            if (!baseEndpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !baseEndpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                baseEndpoint = "https://" + baseEndpoint;
            }

            if (!Uri.TryCreate(baseEndpoint, UriKind.Absolute, out var endpointUri))
                throw new InvalidOperationException($"Invalid S3 Endpoint URL: '{target.S3EndpointUrl}'.");

            bool isLoopback = endpointUri.IsLoopback ||
                              string.Equals(endpointUri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(endpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !isLoopback)
                throw new InvalidOperationException("S3 Endpoint URL must use HTTPS (plaintext HTTP is only permitted for localhost/127.0.0.1 testing).");

            string prefix = string.IsNullOrWhiteSpace(target.S3KeyPrefix) ? string.Empty : RcloneService.SanitizeRelativeRemoteKey(target.S3KeyPrefix) + "/";
            string safeItemKey = RcloneService.SanitizeRelativeRemoteKey(item.RelativeTargetKey);
            if (string.IsNullOrWhiteSpace(safeItemKey))
                throw new InvalidOperationException($"Invalid S3 object key: '{item.RelativeTargetKey}'.");
            string objectKey = (prefix + safeItemKey).Replace('\\', '/');
            string encodedBucket = AwsUriEncodeSegment(target.S3BucketName.Trim());
            string encodedKey = string.Join("/", objectKey.Split('/').Select(AwsUriEncodeSegment));
            var requestUri = new Uri($"{baseEndpoint}/{encodedBucket}/{encodedKey}", UriKind.Absolute);

            var fi = new FileInfo(item.SourceFilePath);
            DateTime utcNow = DateTime.UtcNow;

            string canonicalPath = $"/{encodedBucket}/{encodedKey}";
            var sigHeaders = BuildAwsSigV4Headers(
                "PUT",
                requestUri,
                target.S3Region,
                target.S3AccessKeyId.Trim(),
                FilmrauschDITSuite.Core.Security.DpapiSecretProtector.Unprotect(target.S3SecretAccessKey).Trim(),
                utcNow,
                canonicalPathOverride: canonicalPath);

            using var fileStream = new FileStream(item.SourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var content = new ThrottledStreamContent(fileStream, fi.Length, getMaxSpeedMBps, progress, pauseGate);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = fi.Length;

            using var req = new HttpRequestMessage(HttpMethod.Put, requestUri) { Content = content };
            foreach (var kv in sigHeaders)
            {
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException($"S3 upload failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {body.Trim()}");
            }
        }

        /// <summary>
        /// Builds canonical AWS Signature Version 4 (AWS4-HMAC-SHA256) headers for S3 / Cloudflare R2 / B2 / Wasabi.
        /// Uses UNSIGNED-PAYLOAD streaming so multi-gigabyte proxy files upload with constant memory.
        /// </summary>
        public static Dictionary<string, string> BuildAwsSigV4Headers(
            string httpMethod,
            Uri requestUri,
            string region,
            string accessKeyId,
            string secretAccessKey,
            DateTime utcNow,
            string? canonicalPathOverride = null)
        {
            string normRegion = string.IsNullOrWhiteSpace(region) ? "auto" : region.Trim();
            string amzDate = utcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
            string dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string payloadHash = "UNSIGNED-PAYLOAD";
            string host = requestUri.IsDefaultPort ? requestUri.Host : $"{requestUri.Host}:{requestUri.Port}";

            // Strict RFC 3986 encoding for every path segment so parentheses, '!', '*', and spaces sign identically to AWS S3 / R2!
            string canonicalUri = !string.IsNullOrEmpty(canonicalPathOverride)
                ? canonicalPathOverride
                : "/" + string.Join("/", requestUri.AbsolutePath.TrimStart('/').Split('/').Select(s => AwsUriEncodeSegment(Uri.UnescapeDataString(s))));
            string canonicalHeaders = $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{amzDate}\n";
            string signedHeaders = "host;x-amz-content-sha256;x-amz-date";

            string canonicalRequest = $"{httpMethod.ToUpperInvariant()}\n{canonicalUri}\n\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
            string canonicalRequestHash = Sha256Hex(canonicalRequest);

            string credentialScope = $"{dateStamp}/{normRegion}/s3/aws4_request";
            string stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{credentialScope}\n{canonicalRequestHash}";

            byte[] kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretAccessKey), dateStamp);
            byte[] kRegion = HmacSha256(kDate, normRegion);
            byte[] kService = HmacSha256(kRegion, "s3");
            byte[] kSigning = HmacSha256(kService, "aws4_request");
            string signature = Convert.ToHexString(HmacSha256(kSigning, stringToSign)).ToLowerInvariant();

            string authHeader = $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";

            return new Dictionary<string, string>
            {
                ["x-amz-date"] = amzDate,
                ["x-amz-content-sha256"] = payloadHash,
                ["Authorization"] = authHeader
            };
        }

        private static async Task ApplyBandwidthThrottleAsync(long bytesTransferred, Stopwatch sw, Func<double> getMaxSpeedMBps, CancellationToken ct)
        {
            double maxMBps = getMaxSpeedMBps();
            if (maxMBps <= 0.05) return; // Unlimited

            double expectedSeconds = (bytesTransferred / 1048576.0) / maxMBps;
            double delayMs = (expectedSeconds - sw.Elapsed.TotalSeconds) * 1000.0;
            if (delayMs >= 5.0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delayMs, 2000)), ct);
            }
        }

        private static string AwsUriEncodeSegment(string segment)
        {
            if (string.IsNullOrEmpty(segment)) return string.Empty;
            var sb = new StringBuilder(segment.Length * 2);
            foreach (byte b in Encoding.UTF8.GetBytes(segment))
            {
                char ch = (char)b;
                bool unreserved = (ch >= 'A' && ch <= 'Z') ||
                                  (ch >= 'a' && ch <= 'z') ||
                                  (ch >= '0' && ch <= '9') ||
                                  ch == '-' || ch == '_' || ch == '.' || ch == '~';
                if (unreserved)
                    sb.Append(ch);
                else
                    sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static byte[] HmacSha256(byte[] key, string data)
        {
            using var hmac = new HMACSHA256(key);
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
        }

        private static string Sha256Hex(string text)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public void Dispose() { }

        private sealed class ThrottledStreamContent : HttpContent
        {
            private readonly Stream _source;
            private readonly long _totalLength;
            private readonly Func<double> _getMaxSpeedMBps;
            private readonly IProgress<CloudProgressUpdate>? _progress;
            private readonly AsyncPauseGate? _pauseGate;

            public ThrottledStreamContent(
                Stream source,
                long totalLength,
                Func<double> getMaxSpeedMBps,
                IProgress<CloudProgressUpdate>? progress,
                AsyncPauseGate? pauseGate)
            {
                _source = source;
                _totalLength = totalLength;
                _getMaxSpeedMBps = getMaxSpeedMBps;
                _progress = progress;
                _pauseGate = pauseGate;
            }

            protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
                => SerializeToStreamCoreAsync(stream, CancellationToken.None);

            protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
                => SerializeToStreamCoreAsync(stream, cancellationToken);

            private async Task SerializeToStreamCoreAsync(Stream stream, CancellationToken ct)
            {
                byte[] buffer = new byte[ChunkSize];
                long uploaded = 0;
                var sw = Stopwatch.StartNew();
                int read;
                while ((read = await _source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    if (_pauseGate != null) await _pauseGate.WaitWhilePausedAsync(ct);
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct);
                    uploaded += read;
                    await ApplyBandwidthThrottleAsync(uploaded, sw, _getMaxSpeedMBps, ct);

                    double elapsed = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                    double speed = (uploaded / 1048576.0) / elapsed;
                    double pct = _totalLength > 0 ? Math.Clamp((double)uploaded / _totalLength * 100.0, 0, 100) : 100.0;
                    _progress?.Report(new CloudProgressUpdate(uploaded, _totalLength, pct, speed));
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = _totalLength;
                return true;
            }
        }
    }
}
