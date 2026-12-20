using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.MHL;

namespace FilmrauschDITSuite.IO.Reporting
{
    public sealed record RetroactiveVerifyResult(
        int VerifiedNow,
        int FailedNow,
        int SkippedOffline,
        List<string> WrittenMhlPaths,
        string SummaryMessage);

    /// <summary>
    /// Retroactively verifies copied-but-unverified clips from a cancelled or partial TransferRecord,
    /// updates per-file and run-level verification status, and writes ASC-MHL v2.0 seals for verified clips.
    /// </summary>
    public sealed class RetroactiveVerifyService
    {
        public async Task<RetroactiveVerifyResult> VerifyUnverifiedFilesAsync(
            TransferRecord record,
            IProgress<(int Done, int Total, string CurrentFile)>? progress = null,
            CancellationToken ct = default)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));

            var targets = record.Files
                .Where(f => string.Equals(f.NormalizedState, "Copied (unverified)", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (targets.Count == 0)
            {
                return new RetroactiveVerifyResult(0, 0, 0, new List<string>(), "No unverified files found in this transfer run.");
            }

            int verifiedNow = 0;
            int failedNow = 0;
            int skippedOffline = 0;
            int done = 0;

            var mhlEntriesByRoot = new Dictionary<string, List<MhlEntry>>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in targets)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((done, targets.Count, file.FileName));

                var mode = ResolveVerificationMode(file.HashAlgorithm, record.VerificationMode);
                string mhlAlgo = MapMhlAlgorithm(mode);

                if (file.DestinationPaths.Count == 0)
                {
                    skippedOffline++;
                    done++;
                    continue;
                }

                // Determine expected hash: prefer persisted inline source hash, else re-hash online source file
                string expectedHash = (file.HashValue ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(expectedHash))
                {
                    if (!string.IsNullOrWhiteSpace(file.SourcePath) && File.Exists(file.SourcePath))
                    {
                        expectedHash = await HashFileAsync(file.SourcePath, mode, ct);
                    }
                    else
                    {
                        // If source is offline and no inline hash exists, we can still cross-verify when >= 2 destinations exist
                        var onlineDests = file.DestinationPaths.Where(File.Exists).ToList();
                        if (onlineDests.Count < 2)
                        {
                            skippedOffline++;
                            file.ErrorDetail = "Source card offline and no stored source hash available for verification.";
                            done++;
                            continue;
                        }
                        expectedHash = await HashFileAsync(onlineDests[0], mode, ct);
                    }
                }

                bool allDestinationsMatched = true;
                string? mismatchDetail = null;

                foreach (var destPath in file.DestinationPaths)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(destPath))
                    {
                        allDestinationsMatched = false;
                        mismatchDetail = $"Destination file missing or drive offline: '{destPath}'.";
                        break;
                    }

                    string destHash = await HashFileAsync(destPath, mode, ct);
                    if (!string.Equals(destHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        allDestinationsMatched = false;
                        mismatchDetail = $"Hash mismatch on '{destPath}' (expected {expectedHash[..Math.Min(12, expectedHash.Length)]}, got {destHash[..Math.Min(12, destHash.Length)]}).";
                        break;
                    }
                }

                if (allDestinationsMatched)
                {
                    file.HashAlgorithm = mhlAlgo;
                    file.HashValue = expectedHash;
                    file.Status = "Verified";
                    file.ErrorDetail = null;
                    verifiedNow++;

                    foreach (var destPath in file.DestinationPaths)
                    {
                        string root = ResolveDestinationRoot(destPath, record.Locations);
                        if (!mhlEntriesByRoot.TryGetValue(root, out var list))
                        {
                            list = new List<MhlEntry>();
                            mhlEntriesByRoot[root] = list;
                        }
                        var fi = new FileInfo(destPath);
                        string rel = Path.GetRelativePath(root, destPath);
                        list.Add(new MhlEntry
                        {
                            RelativePath = rel,
                            Size = fi.Length,
                            LastModifiedUtc = fi.LastWriteTimeUtc.ToString("O"),
                            HashAlgorithm = mhlAlgo,
                            HashString = expectedHash
                        });
                    }
                }
                else
                {
                    file.Status = "HashMismatch";
                    file.ActionKind = "Failed";
                    file.ErrorDetail = mismatchDetail ?? "Destination verification failed.";
                    failedNow++;
                }

                done++;
            }

            progress?.Report((targets.Count, targets.Count, string.Empty));

            // Write ASC-MHL v2.0 receipts strictly for verified files
            var writtenMhls = new List<string>();
            if (mhlEntriesByRoot.Count > 0)
            {
                var mhlGen = new AscMhlGenerator();
                foreach (var kv in mhlEntriesByRoot)
                {
                    try
                    {
                        if (Directory.Exists(kv.Key) && kv.Value.Count > 0)
                        {
                            string mhlPath = mhlGen.GenerateReceipt(kv.Key, kv.Value, record.JobName);
                            writtenMhls.Add(mhlPath);
                            if (!record.MhlPaths.Contains(mhlPath, StringComparer.OrdinalIgnoreCase))
                                record.MhlPaths.Add(mhlPath);
                        }
                    }
                    catch { }
                }
            }

            // Recompute run-level status honestly
            record.FilesFailed = record.Files.Count(f =>
                string.Equals(f.NormalizedState, "Failed", StringComparison.OrdinalIgnoreCase));

            if (record.UnverifiedFilesCount == 0 && record.FilesFailed == 0 && record.IncompleteFilesCount == 0)
            {
                record.Status = "Completed";
                record.CancellationPhase = string.Empty;
            }
            else if (verifiedNow > 0 && string.Equals(record.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) && record.UnverifiedFilesCount == 0)
            {
                record.CancellationPhase = "copied clips verified";
            }

            record.PostOffloadNotes.Add(
                $"[{DateTime.Now:HH:mm:ss}] Retroactive verification: {verifiedNow} verified, {failedNow} failed, {skippedOffline} skipped/offline" +
                (writtenMhls.Count > 0 ? $" ({writtenMhls.Count} ASC-MHL receipt(s) written)" : string.Empty) + ".");

            string msg = failedNow > 0
                ? $"Verification finished with issues: {verifiedNow} verified, {failedNow} mismatch/missing, {skippedOffline} offline."
                : skippedOffline > 0
                    ? $"Verified {verifiedNow} clip(s); {skippedOffline} clip(s) skipped because source/destination was offline."
                    : $"Verified all {verifiedNow} clip(s) and wrote {writtenMhls.Count} ASC-MHL v2.0 seal(s).";

            return new RetroactiveVerifyResult(verifiedNow, failedNow, skippedOffline, writtenMhls, msg);
        }

        private static string ResolveDestinationRoot(string destFilePath, IReadOnlyList<string> knownLocations)
        {
            foreach (var loc in knownLocations)
            {
                if (string.IsNullOrWhiteSpace(loc)) continue;
                string clean = Path.TrimEndingDirectorySeparator(loc.Trim());
                if (destFilePath.StartsWith(clean + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    destFilePath.StartsWith(clean + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return clean;
                }
            }
            return Path.GetDirectoryName(destFilePath) ?? destFilePath;
        }

        private static VerificationMode ResolveVerificationMode(string? fileAlgo, string? recordMode)
        {
            string raw = !string.IsNullOrWhiteSpace(fileAlgo) ? fileAlgo : (recordMode ?? string.Empty);
            string low = raw.Trim().ToLowerInvariant();
            if (low.Contains("xxh128") || low.Contains("xxhash3-128") || low.Contains("128")) return VerificationMode.XxHash3_128;
            if (low.Contains("xxh3") || low.Contains("xxhash3")) return VerificationMode.XxHash3_64;
            if (low.Contains("xxh64") || low.Contains("xxhash64")) return VerificationMode.XxHash64;
            if (low.Contains("sha256") || low.Contains("sha-256")) return VerificationMode.SHA256;
            if (low.Contains("sha1") || low.Contains("sha-1")) return VerificationMode.SHA1;
            if (low.Contains("md5")) return VerificationMode.MD5;
            return VerificationMode.XxHash3_64;
        }

        private static string MapMhlAlgorithm(VerificationMode mode) => mode switch
        {
            VerificationMode.XxHash3_128 => "xxh128",
            VerificationMode.XxHash3_64 => "xxh3",
            VerificationMode.XxHash64 => "xxh64",
            VerificationMode.SHA256 => "sha256",
            VerificationMode.SHA1 => "sha1",
            VerificationMode.MD5 => "md5",
            _ => "xxh3"
        };

        private static async Task<string> HashFileAsync(string path, VerificationMode mode, CancellationToken ct)
        {
            using var hasher = new StreamingHasher(mode);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
            byte[] buf = new byte[4 * 1024 * 1024];
            int read;
            while ((read = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct)) > 0)
            {
                hasher.Append(buf.AsSpan(0, read));
            }
            return hasher.FinalizeHash().Hex;
        }
    }
}
