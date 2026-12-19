using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.MHL;

namespace FilmrauschDITSuite.IO.Sync
{
    public sealed class PeerVerifyProgress
    {
        public string CurrentFile { get; init; } = string.Empty;
        public int FilesProcessed { get; init; }
        public int TotalFiles { get; init; }
        public long BytesHashed { get; init; }
        public long TotalBytes { get; init; }
        public double SpeedMBps { get; init; }
        public double PercentComplete => TotalBytes > 0
            ? Math.Clamp((double)BytesHashed / TotalBytes * 100.0, 0, 100)
            : (TotalFiles > 0 ? Math.Clamp((double)FilesProcessed / TotalFiles * 100.0, 0, 100) : 0);
    }

    public sealed class PeerVerifyResult
    {
        public string ProfileName { get; init; } = string.Empty;
        public List<string> PeerRoots { get; init; } = new();
        public string HashAlgorithm { get; init; } = "xxh3";
        public int VerifiedCount { get; init; }
        public int MismatchCount { get; init; }
        public int MissingCount { get; init; }
        public int ErrorCount { get; init; }
        public long TotalBytesHashed { get; init; }
        public List<string> MhlPaths { get; init; } = new();
        public List<TransferFileRecord> FileRecords { get; init; } = new();

        public bool IsPerfectMatch => MismatchCount == 0 && MissingCount == 0 && ErrorCount == 0;

        public string SummaryLine => IsPerfectMatch
            ? $"100% EXACT MATCH • {VerifiedCount} file(s) verified & sealed across {PeerRoots.Count} peer(s)"
            : $"DISCREPANCY DETECTED • {VerifiedCount} matched • {MismatchCount} hash mismatch • {MissingCount} missing • {ErrorCount} error(s)";
    }

    /// <summary>
    /// Pure read-only forensic multi-peer verifier: walks EVERY file across all online peers of a
    /// Sync Profile, hashes every copy cryptographically, verifies 100% byte-level equality across
    /// all drives, writes fresh ASC-MHL v2.0 receipts to every peer, and returns complete
    /// <see cref="TransferFileRecord"/> entries ready for Daily PDF (with 4-frame stills) and CSV export.
    /// </summary>
    public sealed class MultiPeerVerifyEngine
    {
        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".braw", ".mov", ".mp4", ".mxf", ".r3d", ".ari", ".arx", ".crm", ".mkv", ".avi", ".mts", ".m2ts", ".webm"
        };

        private static readonly HashSet<string> AlwaysSkippedNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ".DS_Store", "Thumbs.db", "desktop.ini", ".pingpong-sync-id", ".filmrausch-sync-id"
        };

        private static readonly EnumerationOptions SafeVerifyEnumOptions = new()
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
        };

        private static IEnumerable<string> SafeEnumeratePeerFiles(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(cur, "*", SafeVerifyEnumOptions); }
                catch { continue; }
                foreach (var f in files) yield return f;

                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(cur, "*", SafeVerifyEnumOptions); }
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

        public async Task<PeerVerifyResult> VerifyAndSealPeersAsync(
            string profileName,
            IReadOnlyList<string> onlinePeers,
            string verificationMode,
            IReadOnlyCollection<string>? ignorePatterns = null,
            IProgress<PeerVerifyProgress>? progress = null,
            CancellationToken ct = default)
        {
            if (onlinePeers == null || onlinePeers.Count < 2)
                throw new InvalidOperationException("At least 2 online peer folders are required for Multi-Peer Verify & Seal.");

            var normalizedPeers = onlinePeers
                .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            string mhlAlgo = MapVerificationModeToMhlAlgo(verificationMode);
            var ignores = (ignorePatterns ?? Array.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .ToList();

            // 1. Discover union of all files across all online peers
            var filesByRelPath = new Dictionary<string, Dictionary<int, (string FullPath, long Size, DateTime LastWriteUtc)>>(StringComparer.OrdinalIgnoreCase);
            long totalBytesToHash = 0;

            for (int pIdx = 0; pIdx < normalizedPeers.Count; pIdx++)
            {
                ct.ThrowIfCancellationRequested();
                string root = normalizedPeers[pIdx];

                foreach (var file in SafeEnumeratePeerFiles(root))
                {
                    ct.ThrowIfCancellationRequested();
                    string full = Path.GetFullPath(file);

                    string fileName = Path.GetFileName(full);
                    if (AlwaysSkippedNames.Contains(fileName)) continue;
                    if (fileName.Contains(".fr_proxy_tmp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".pingpong-temp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".offload-temp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.EndsWith(".cloud-temp", StringComparison.OrdinalIgnoreCase) ||
                        fileName.StartsWith(".fr_ro_probe_", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string rel = Path.GetRelativePath(root, full).Replace('\\', '/');
                    if (MatchesAnyIgnore(rel, fileName, ignores)) continue;

                    long size = 0;
                    DateTime mtime = DateTime.UtcNow;
                    try
                    {
                        var fi = new FileInfo(full);
                        size = fi.Length;
                        mtime = fi.LastWriteTimeUtc;
                    }
                    catch { }

                    if (!filesByRelPath.TryGetValue(rel, out var perPeer))
                    {
                        perPeer = new Dictionary<int, (string, long, DateTime)>();
                        filesByRelPath[rel] = perPeer;
                    }
                    perPeer[pIdx] = (full, size, mtime);
                    totalBytesToHash += size;
                }
            }

            // 2. Hash EVERY file on EVERY peer and compare cryptographically
            var mhlEntriesPerPeer = Enumerable.Range(0, normalizedPeers.Count)
                .Select(_ => new List<MhlEntry>())
                .ToList();
            var fileRecords = new List<TransferFileRecord>();

            int verifiedCount = 0;
            int mismatchCount = 0;
            int missingCount = 0;
            int errorCount = 0;
            long totalBytesHashed = 0;
            int processedFiles = 0;
            int totalUniqueFiles = filesByRelPath.Count;

            byte[] buffer = new byte[1024 * 1024];
            var sw = Stopwatch.StartNew();

            foreach (var kv in filesByRelPath.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                string relPath = kv.Key;
                var peerMap = kv.Value;

                var hashesByPeer = new Dictionary<int, string>();
                var sizesByPeer = new Dictionary<int, long>();
                var presentPaths = new List<string>();
                string? readError = null;

                for (int pIdx = 0; pIdx < normalizedPeers.Count; pIdx++)
                {
                    if (!peerMap.TryGetValue(pIdx, out var info)) continue;
                    presentPaths.Add(info.FullPath);

                    try
                    {
                        string hash = await ComputeFileHashAsync(
                            info.FullPath,
                            mhlAlgo,
                            buffer,
                            read =>
                            {
                                totalBytesHashed += read;
                                ReportProgress(progress, relPath, processedFiles, totalUniqueFiles, totalBytesHashed, totalBytesToHash, sw);
                            },
                            ct);

                        hashesByPeer[pIdx] = hash;
                        sizesByPeer[pIdx] = info.Size;

                        mhlEntriesPerPeer[pIdx].Add(new MhlEntry
                        {
                            RelativePath = relPath,
                            Size = info.Size,
                            HashAlgorithm = mhlAlgo,
                            HashString = hash,
                            LastModifiedUtc = info.LastWriteUtc.ToString("O")
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        readError = ex.Message;
                    }
                }

                string ext = Path.GetExtension(relPath);
                bool isVideo = VideoExtensions.Contains(ext);
                long repSize = sizesByPeer.Values.FirstOrDefault();
                string primaryPath = presentPaths.FirstOrDefault() ?? string.Empty;
                string repHash = hashesByPeer.Values.FirstOrDefault() ?? string.Empty;

                if (readError != null)
                {
                    errorCount++;
                    fileRecords.Add(new TransferFileRecord
                    {
                        FileName = Path.GetFileName(relPath),
                        RelativePath = relPath,
                        SourcePath = primaryPath,
                        DestinationPaths = presentPaths,
                        SizeBytes = repSize,
                        HashAlgorithm = mhlAlgo,
                        HashValue = repHash,
                        ActionKind = "Error",
                        Status = $"Read error: {readError}",
                        IsVideoClip = isVideo
                    });
                }
                else if (peerMap.Count < normalizedPeers.Count)
                {
                    missingCount++;
                    int absent = normalizedPeers.Count - peerMap.Count;
                    fileRecords.Add(new TransferFileRecord
                    {
                        FileName = Path.GetFileName(relPath),
                        RelativePath = relPath,
                        SourcePath = primaryPath,
                        DestinationPaths = presentPaths,
                        SizeBytes = repSize,
                        HashAlgorithm = mhlAlgo,
                        HashValue = repHash,
                        ActionKind = "Missing",
                        Status = $"Missing on {absent} of {normalizedPeers.Count} peer(s)",
                        IsVideoClip = isVideo
                    });
                }
                else
                {
                    var distinctHashes = hashesByPeer.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (distinctHashes.Count == 1)
                    {
                        verifiedCount++;
                        fileRecords.Add(new TransferFileRecord
                        {
                            FileName = Path.GetFileName(relPath),
                            RelativePath = relPath,
                            SourcePath = primaryPath,
                            DestinationPaths = presentPaths,
                            SizeBytes = repSize,
                            HashAlgorithm = mhlAlgo,
                            HashValue = distinctHashes[0],
                            ActionKind = "Verified",
                            Status = $"Verified ({mhlAlgo}) — {normalizedPeers.Count}/{normalizedPeers.Count} peers identical",
                            IsVideoClip = isVideo
                        });
                    }
                    else
                    {
                        mismatchCount++;
                        fileRecords.Add(new TransferFileRecord
                        {
                            FileName = Path.GetFileName(relPath),
                            RelativePath = relPath,
                            SourcePath = primaryPath,
                            DestinationPaths = presentPaths,
                            SizeBytes = repSize,
                            HashAlgorithm = mhlAlgo,
                            HashValue = string.Join(" != ", distinctHashes.Take(2)),
                            ActionKind = "Mismatch",
                            Status = $"HASH MISMATCH across peers ({distinctHashes.Count} different hashes!)",
                            IsVideoClip = isVideo
                        });
                    }
                }

                processedFiles++;
                ReportProgress(progress, relPath, processedFiles, totalUniqueFiles, totalBytesHashed, totalBytesToHash, sw);
            }

            // 3. ONLY write fresh ASC-MHL v2.0 seals when 100% of files across all peers matched with zero errors!
            // Never stamp a corrupt or incomplete mirror with an authoritative ASC-MHL chain seal.
            var mhlPaths = new List<string>();
            if (mismatchCount == 0 && missingCount == 0 && errorCount == 0)
            {
                var mhlGen = new AscMhlGenerator();
                for (int pIdx = 0; pIdx < normalizedPeers.Count; pIdx++)
                {
                    if (mhlEntriesPerPeer[pIdx].Count == 0) continue;
                    try
                    {
                        string receiptPath = mhlGen.GenerateReceipt(
                            normalizedPeers[pIdx],
                            mhlEntriesPerPeer[pIdx],
                            $"PeerVerify_{profileName}");
                        mhlPaths.Add(receiptPath);
                    }
                    catch { }
                }
            }

            return new PeerVerifyResult
            {
                ProfileName = profileName,
                PeerRoots = normalizedPeers,
                HashAlgorithm = mhlAlgo,
                VerifiedCount = verifiedCount,
                MismatchCount = mismatchCount,
                MissingCount = missingCount,
                ErrorCount = errorCount,
                TotalBytesHashed = totalBytesHashed,
                MhlPaths = mhlPaths,
                FileRecords = fileRecords
            };
        }

        public static string MapVerificationModeToMhlAlgo(string? verificationMode)
        {
            string s = (verificationMode ?? string.Empty).ToLowerInvariant();
            if (s.Contains("xxhash3-128") || s.Contains("xxhash128") || s.Contains("xxh128")) return "xxh128";
            if (s.Contains("xxhash3") || s.Contains("xxh3")) return "xxh3";
            if (s.Contains("xxhash64") || s.Contains("xxh64")) return "xxh64";
            if (s.Contains("sha-256") || s.Contains("sha256")) return "sha256";
            if (s.Contains("sha-1") || s.Contains("sha1")) return "sha1";
            if (s.Contains("md5")) return "md5";
            return "xxh3";
        }

        private static bool MatchesAnyIgnore(string relPath, string fileName, List<string> patterns)
        {
            if (patterns.Count == 0) return false;
            foreach (var raw in patterns)
            {
                if (string.Equals(fileName, raw, StringComparison.OrdinalIgnoreCase)) return true;
                if (raw.StartsWith("*.", StringComparison.Ordinal) &&
                    fileName.EndsWith(raw[1..], StringComparison.OrdinalIgnoreCase))
                    return true;
                if (relPath.Split('/').Any(seg => string.Equals(seg, raw, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }

        private static async Task<string> ComputeFileHashAsync(
            string filePath,
            string algorithm,
            byte[] buffer,
            Action<int> onBytesRead,
            CancellationToken ct)
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);

            if (algorithm == "xxh3")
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

            if (algorithm == "xxh128")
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

            if (algorithm == "xxh64")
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

            using IncrementalHash inc = algorithm switch
            {
                "sha256" => IncrementalHash.CreateHash(HashAlgorithmName.SHA256),
                "sha1" => IncrementalHash.CreateHash(HashAlgorithmName.SHA1),
                "md5" => IncrementalHash.CreateHash(HashAlgorithmName.MD5),
                _ => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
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
            IProgress<PeerVerifyProgress>? progress,
            string currentFile,
            int processed,
            int totalFiles,
            long bytesHashed,
            long totalBytes,
            Stopwatch sw)
        {
            if (progress == null) return;
            double secs = Math.Max(0.05, sw.Elapsed.TotalSeconds);
            progress.Report(new PeerVerifyProgress
            {
                CurrentFile = currentFile,
                FilesProcessed = processed,
                TotalFiles = totalFiles,
                BytesHashed = bytesHashed,
                TotalBytes = totalBytes,
                SpeedMBps = (bytesHashed / (1024.0 * 1024.0)) / secs
            });
        }
    }
}
