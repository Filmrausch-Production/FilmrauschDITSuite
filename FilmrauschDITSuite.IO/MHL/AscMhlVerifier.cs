using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO.MHL
{
    /// <summary>
    /// Standalone ASC-MHL v2.0 chain &amp; manifest cryptographic verifier.
    /// Supports both Filmrausch's ASC-MHL v2.0 receipts and standard third-party ASC-MHL v2.0
    /// manifests (Silverstack, ShotPut Pro, OffShoot, DaVinci Resolve).
    /// </summary>
    public sealed class AscMhlVerifier
    {
        private static readonly XmlReaderSettings SafeXmlReaderSettings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024
        };

        private static readonly HashSet<string> SupportedAlgorithmTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "xxh3", "xxh64", "xxh128", "xxhash3", "xxhash64", "xxhash128",
            "sha256", "sha-256", "sha1", "sha-1", "md5"
        };

        private static readonly HashSet<string> IgnoredSystemFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            ".DS_Store", "Thumbs.db", "desktop.ini", ".pingpong-sync-id", ".filmrausch-sync-id"
        };

        private static readonly EnumerationOptions SafeDiskEnumOptions = new()
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
        };

        private static IEnumerable<string> SafeEnumerateVerificationDiskFiles(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(cur, "*", SafeDiskEnumOptions); }
                catch { continue; }
                foreach (var f in files) yield return f;

                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(cur, "*", SafeDiskEnumOptions); }
                catch { continue; }
                foreach (var d in subDirs)
                {
                    string leaf = Path.GetFileName(d);
                    if (string.Equals(leaf, "ascmhl", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, ".filmrausch-sync-undo", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, ".Spotlight-V100", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, ".fseventsd", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(leaf, ".Trashes", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stack.Push(d);
                }
            }
        }

        public async Task<MhlVerificationReport> VerifyFolderAsync(
            string rootFolderPath,
            IProgress<MhlVerificationProgress>? progress = null,
            CancellationToken ct = default)
        {
            var startedUtc = DateTime.UtcNow;
            string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootFolderPath));

            if (!Directory.Exists(fullRoot))
            {
                return new MhlVerificationReport
                {
                    RootFolderPath = fullRoot,
                    StartedUtc = startedUtc,
                    CompletedUtc = DateTime.UtcNow,
                    Items = new List<MhlFileVerificationItem>
                    {
                        new()
                        {
                            RelativePath = fullRoot,
                            Status = MhlFileVerificationStatus.Error,
                            Detail = "Selected folder does not exist or drive is offline."
                        }
                    }
                };
            }

            // Locate ascmhl/ directory (accept either root folder or the ascmhl/ folder itself)
            string mhlDir = string.Equals(Path.GetFileName(fullRoot), "ascmhl", StringComparison.OrdinalIgnoreCase)
                ? fullRoot
                : Path.Combine(fullRoot, "ascmhl");

            if (string.Equals(Path.GetFileName(fullRoot), "ascmhl", StringComparison.OrdinalIgnoreCase))
            {
                fullRoot = Path.GetDirectoryName(fullRoot) ?? fullRoot;
            }

            var manifestPaths = DiscoverManifestFiles(mhlDir);
            if (manifestPaths.Count == 0)
            {
                return new MhlVerificationReport
                {
                    RootFolderPath = fullRoot,
                    ManifestCount = 0,
                    StartedUtc = startedUtc,
                    CompletedUtc = DateTime.UtcNow
                };
            }

            // Parse all generations in chronological order (latest generation wins if same file re-hashed)
            var expectedByRelPath = new Dictionary<string, (MhlEntry Entry, string ManifestName)>(StringComparer.OrdinalIgnoreCase);
            var parseErrors = new List<MhlFileVerificationItem>();

            foreach (var mhlPath in manifestPaths)
            {
                string mhlName = Path.GetFileName(mhlPath);
                try
                {
                    foreach (var entry in ParseManifest(mhlPath))
                    {
                        string normRel = NormalizeRelativePath(entry.RelativePath);
                        if (string.IsNullOrEmpty(normRel)) continue;
                        entry.RelativePath = normRel;
                        expectedByRelPath[normRel] = (entry, mhlName);
                    }
                }
                catch (Exception ex)
                {
                    parseErrors.Add(new MhlFileVerificationItem
                    {
                        RelativePath = $"ascmhl/{mhlName}",
                        ManifestFileName = mhlName,
                        Status = MhlFileVerificationStatus.Error,
                        Detail = $"Failed to parse MHL manifest: {ex.Message}"
                    });
                }
            }

            var items = new List<MhlFileVerificationItem>(parseErrors);
            long totalExpectedBytes = 0;
            foreach (var v in expectedByRelPath.Values)
            {
                if (v.Entry.Size > 0)
                {
                    totalExpectedBytes = unchecked(totalExpectedBytes + v.Entry.Size);
                }
            }
            long totalBytesHashed = 0;
            int processed = 0;
            int totalFiles = expectedByRelPath.Count;
            var sw = Stopwatch.StartNew();

            byte[] buffer = new byte[1024 * 1024]; // 1 MB streaming buffer
            bool cancelled = false;

            foreach (var kv in expectedByRelPath.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var (entry, manifestName) = kv.Value;
                string safeFull = ResolveSafePath(fullRoot, entry.RelativePath);

                if (string.IsNullOrEmpty(safeFull))
                {
                    items.Add(new MhlFileVerificationItem
                    {
                        RelativePath = entry.RelativePath,
                        ExpectedSizeBytes = entry.Size,
                        Algorithm = entry.HashAlgorithm,
                        ExpectedHash = entry.HashString,
                        ManifestFileName = manifestName,
                        Status = MhlFileVerificationStatus.Error,
                        Detail = "Rejected unsafe path traversal entry in MHL."
                    });
                    processed++;
                    continue;
                }

                if (!File.Exists(safeFull))
                {
                    items.Add(new MhlFileVerificationItem
                    {
                        RelativePath = entry.RelativePath,
                        FullPath = safeFull,
                        ExpectedSizeBytes = entry.Size,
                        Algorithm = entry.HashAlgorithm,
                        ExpectedHash = entry.HashString,
                        ManifestFileName = manifestName,
                        Status = MhlFileVerificationStatus.Missing,
                        Detail = "File listed in ASC-MHL manifest is missing from disk."
                    });
                    processed++;
                    ReportProgress(progress, entry.RelativePath, processed, totalFiles, totalBytesHashed, totalExpectedBytes, sw);
                    continue;
                }

                try
                {
                    var fi = new FileInfo(safeFull);
                    long actualSize = fi.Length;
                    string actualHash = await ComputeFileHashAsync(
                        safeFull,
                        entry.HashAlgorithm,
                        buffer,
                        bytesRead =>
                        {
                            totalBytesHashed += bytesRead;
                            ReportProgress(progress, entry.RelativePath, processed, totalFiles, totalBytesHashed, totalExpectedBytes, sw);
                        },
                        ct);

                    bool hashMatches = string.Equals(actualHash, entry.HashString?.Trim(), StringComparison.OrdinalIgnoreCase);
                    bool sizeMatches = entry.Size <= 0 || actualSize == entry.Size;

                    if (hashMatches && sizeMatches)
                    {
                        items.Add(new MhlFileVerificationItem
                        {
                            RelativePath = entry.RelativePath,
                            FullPath = safeFull,
                            ExpectedSizeBytes = entry.Size,
                            ActualSizeBytes = actualSize,
                            Algorithm = entry.HashAlgorithm,
                            ExpectedHash = entry.HashString ?? string.Empty,
                            ActualHash = actualHash,
                            ManifestFileName = manifestName,
                            Status = MhlFileVerificationStatus.VerifiedOk,
                            Detail = $"{entry.HashAlgorithm} match"
                        });
                    }
                    else
                    {
                        string reason = !hashMatches
                            ? $"Hash mismatch! Expected {entry.HashString}, got {actualHash}"
                            : $"Size mismatch! Expected {entry.Size} bytes, got {actualSize} bytes";

                        items.Add(new MhlFileVerificationItem
                        {
                            RelativePath = entry.RelativePath,
                            FullPath = safeFull,
                            ExpectedSizeBytes = entry.Size,
                            ActualSizeBytes = actualSize,
                            Algorithm = entry.HashAlgorithm,
                            ExpectedHash = entry.HashString ?? string.Empty,
                            ActualHash = actualHash,
                            ManifestFileName = manifestName,
                            Status = MhlFileVerificationStatus.HashMismatch,
                            Detail = reason
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    items.Add(new MhlFileVerificationItem
                    {
                        RelativePath = entry.RelativePath,
                        FullPath = safeFull,
                        ExpectedSizeBytes = entry.Size,
                        Algorithm = entry.HashAlgorithm,
                        ExpectedHash = entry.HashString ?? string.Empty,
                        ManifestFileName = manifestName,
                        Status = MhlFileVerificationStatus.Error,
                        Detail = ex.Message
                    });
                }

                processed++;
                ReportProgress(progress, entry.RelativePath, processed, totalFiles, totalBytesHashed, totalExpectedBytes, sw);
            }

            // Detect extra / unlisted files on disk (outside ascmhl/ and system junk)
            if (!cancelled)
            {
                foreach (var diskFile in SafeEnumerateVerificationDiskFiles(fullRoot))
                {
                    if (ct.IsCancellationRequested) { cancelled = true; break; }
                    string fullDisk = Path.GetFullPath(diskFile);
                    string fileName = Path.GetFileName(fullDisk);
                    if (IgnoredSystemFiles.Contains(fileName)) continue;
                    if (fileName.Contains(".fr_proxy_tmp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".pingpong-temp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".offload-temp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".cloud-temp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.StartsWith(".fr_ro_probe_", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string rel = NormalizeRelativePath(Path.GetRelativePath(fullRoot, fullDisk));
                    if (!expectedByRelPath.ContainsKey(rel))
                    {
                        long len = 0;
                        try { len = new FileInfo(fullDisk).Length; } catch { }
                        items.Add(new MhlFileVerificationItem
                        {
                            RelativePath = rel,
                            FullPath = fullDisk,
                            ActualSizeBytes = len,
                            Status = MhlFileVerificationStatus.ExtraUnlisted,
                            Detail = "File exists on disk but is not listed in the ASC-MHL manifest."
                        });
                    }
                }
            }

            // Order problems first so DIT immediately sees any Hash Mismatch / Missing files at the top
            var orderedItems = items
                .OrderBy(i => i.Status switch
                {
                    MhlFileVerificationStatus.HashMismatch => 0,
                    MhlFileVerificationStatus.Missing => 1,
                    MhlFileVerificationStatus.Error => 2,
                    MhlFileVerificationStatus.ExtraUnlisted => 3,
                    _ => 4
                })
                .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new MhlVerificationReport
            {
                RootFolderPath = fullRoot,
                ManifestCount = manifestPaths.Count,
                ManifestFiles = manifestPaths.Select(p => Path.GetFileName(p) ?? p).ToList(),
                StartedUtc = startedUtc,
                CompletedUtc = DateTime.UtcNow,
                TotalBytesVerified = totalBytesHashed,
                WasCancelled = cancelled,
                Items = orderedItems
            };
        }

        private static List<string> DiscoverManifestFiles(string mhlDir)
        {
            var result = new List<string>();
            if (!Directory.Exists(mhlDir)) return result;

            string chainPath = Path.Combine(mhlDir, "ascmhl_chain.xml");
            if (File.Exists(chainPath))
            {
                try
                {
                    using var reader = XmlReader.Create(chainPath, SafeXmlReaderSettings);
                    var doc = XDocument.Load(reader);
                    foreach (var el in doc.Descendants())
                    {
                        if (string.Equals(el.Name.LocalName, "mhlfile", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(el.Name.LocalName, "path", StringComparison.OrdinalIgnoreCase))
                        {
                            string rawName = el.Value?.Trim() ?? string.Empty;
                            if (string.IsNullOrEmpty(rawName)) continue;
                            // Strict confinement inside mhlDir + .mhl extension check so crafted ascmhl_chain.xml
                            // can never point outside ascmhl/ or trigger SMB/UNC network probes!
                            string candidate = ResolveSafePath(mhlDir, rawName);
                            if (!string.IsNullOrEmpty(candidate) &&
                                string.Equals(Path.GetExtension(candidate), ".mhl", StringComparison.OrdinalIgnoreCase) &&
                                File.Exists(candidate) &&
                                !result.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                            {
                                result.Add(candidate);
                            }
                        }
                    }
                }
                catch { }
            }

            // Fallback or include any unchained *.mhl files in chronological order
            foreach (var file in Directory.EnumerateFiles(mhlDir, "*.mhl", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string full = Path.GetFullPath(file);
                if (!result.Contains(full, StringComparer.OrdinalIgnoreCase))
                    result.Add(full);
            }

            return result;
        }

        private static List<MhlEntry> ParseManifest(string mhlPath)
        {
            var entries = new List<MhlEntry>();
            using var reader = XmlReader.Create(mhlPath, SafeXmlReaderSettings);
            var doc = XDocument.Load(reader);

            foreach (var hashEl in doc.Descendants().Where(e => string.Equals(e.Name.LocalName, "hash", StringComparison.OrdinalIgnoreCase)))
            {
                // Format A: Filmrausch <hash><file><path>...<size>...</file><hashformat>...</hashformat><hashvalue>...</hashvalue></hash>
                var fileEl = hashEl.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "file", StringComparison.OrdinalIgnoreCase));
                string? relPath = fileEl?.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "path", StringComparison.OrdinalIgnoreCase))?.Value;
                string? sizeText = fileEl?.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "size", StringComparison.OrdinalIgnoreCase))?.Value;

                // Format B: Standard ASC-MHL v2.0 <hash><path size="...">...</path><xxh64>...</xxh64></hash>
                if (string.IsNullOrWhiteSpace(relPath))
                {
                    var pathEl = hashEl.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "path", StringComparison.OrdinalIgnoreCase));
                    relPath = pathEl?.Value;
                    sizeText ??= pathEl?.Attribute("size")?.Value;
                }

                if (string.IsNullOrWhiteSpace(relPath)) continue;

                string? algo = hashEl.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "hashformat", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
                string? hashVal = hashEl.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "hashvalue", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();

                if (string.IsNullOrWhiteSpace(algo) || string.IsNullOrWhiteSpace(hashVal))
                {
                    foreach (var child in hashEl.Elements())
                    {
                        if (SupportedAlgorithmTags.Contains(child.Name.LocalName) && !string.IsNullOrWhiteSpace(child.Value))
                        {
                            algo = child.Name.LocalName.ToLowerInvariant();
                            hashVal = child.Value.Trim();
                            break;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(algo) || string.IsNullOrWhiteSpace(hashVal)) continue;

                long.TryParse(sizeText?.Trim(), out long parsedSize);
                entries.Add(new MhlEntry
                {
                    RelativePath = relPath.Trim(),
                    Size = parsedSize,
                    HashAlgorithm = algo,
                    HashString = hashVal
                });
            }

            return entries;
        }

        private static async Task<string> ComputeFileHashAsync(
            string filePath,
            string algorithm,
            byte[] buffer,
            Action<int> onBytesRead,
            CancellationToken ct)
        {
            string normAlgo = (algorithm ?? "xxh64").Trim().ToLowerInvariant().Replace("-", string.Empty);

            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);

            if (normAlgo is "xxh3" or "xxhash3" or "xxh364")
            {
                var h = new XxHash3();
                int read;
                while ((read = await fs.ReadAsync(buffer, ct)) > 0)
                {
                    h.Append(buffer.AsSpan(0, read));
                    onBytesRead(read);
                }
                return Convert.ToHexString(h.GetCurrentHash()).ToLowerInvariant();
            }

            if (normAlgo is "xxh128" or "xxhash128")
            {
                var h = new XxHash128();
                int read;
                while ((read = await fs.ReadAsync(buffer, ct)) > 0)
                {
                    h.Append(buffer.AsSpan(0, read));
                    onBytesRead(read);
                }
                return Convert.ToHexString(h.GetCurrentHash()).ToLowerInvariant();
            }

            if (normAlgo is "xxh64" or "xxhash64")
            {
                var h = new XxHash64();
                int read;
                while ((read = await fs.ReadAsync(buffer, ct)) > 0)
                {
                    h.Append(buffer.AsSpan(0, read));
                    onBytesRead(read);
                }
                return h.GetCurrentHashAsUInt64().ToString("x16");
            }

            using IncrementalHash inc = normAlgo switch
            {
                "sha256" => IncrementalHash.CreateHash(HashAlgorithmName.SHA256),
                "sha1" => IncrementalHash.CreateHash(HashAlgorithmName.SHA1),
                "md5" => IncrementalHash.CreateHash(HashAlgorithmName.MD5),
                _ => throw new NotSupportedException($"Unsupported ASC-MHL hash algorithm '{algorithm}'.")
            };

            {
                int read;
                while ((read = await fs.ReadAsync(buffer, ct)) > 0)
                {
                    inc.AppendData(buffer, 0, read);
                    onBytesRead(read);
                }
                return Convert.ToHexString(inc.GetCurrentHash()).ToLowerInvariant();
            }
        }

        private static void ReportProgress(
            IProgress<MhlVerificationProgress>? progress,
            string currentFile,
            int processed,
            int totalFiles,
            long bytesHashed,
            long totalBytes,
            Stopwatch sw)
        {
            if (progress == null) return;
            double secs = Math.Max(0.05, sw.Elapsed.TotalSeconds);
            progress.Report(new MhlVerificationProgress
            {
                CurrentFile = currentFile,
                FilesProcessed = processed,
                TotalFiles = totalFiles,
                BytesHashed = bytesHashed,
                TotalBytes = totalBytes,
                SpeedMBps = (bytesHashed / (1024.0 * 1024.0)) / secs
            });
        }

        private static string NormalizeRelativePath(string raw)
            => (raw ?? string.Empty).Replace('\\', '/').Trim().TrimStart('/');

        private static string ResolveSafePath(string fullRoot, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
                return string.Empty;

            try
            {
                string normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullRoot));
                string rootPrefix = normRoot.EndsWith(Path.DirectorySeparatorChar)
                    ? normRoot
                    : normRoot + Path.DirectorySeparatorChar;
                string combined = Path.GetFullPath(Path.Combine(normRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
                return combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ? combined : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
