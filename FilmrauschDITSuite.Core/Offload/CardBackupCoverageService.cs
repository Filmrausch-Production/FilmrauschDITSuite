using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.Core.Offload
{
    public sealed record CardClipFingerprint(
        string RelativePath,
        long SizeBytes,
        long LastWriteUtcTicks);

    public sealed class BackedUpCardClip
    {
        public string RelativePath { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public string HashValue { get; set; } = string.Empty;
        public List<string> VerifiedDestinationRoots { get; set; } = new();
        public DateTime LastVerifiedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class CardCoverageRecord
    {
        public string CardKey { get; set; } = string.Empty;
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        public Dictionary<string, BackedUpCardClip> Clips { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed record CardSplitCoverageSummary(
        int TotalClipsOnCard,
        int AlreadyFullyBackedUpCount,
        int CoveredAfterThisOffloadCount,
        int RemainingUncoveredAfterThisOffloadCount,
        bool IsFinalSplitOffload,
        bool CanUnlockFakeFormat,
        string CoverageSummaryDisplay);

    /// <summary>
    /// Persistent Split-Card Multi-Offload Coverage Tracker (Track A5).
    /// Tracks which clips on a camera card/drive have already been cryptographically verified
    /// across multiple sequential partial offloads into different folders, rolls, shoot days, or projects.
    /// Automatically unlocks Parashoot Fake-Format on the final split offload once 100% of non-ignored
    /// clips on the card reach >= requiredBackupsPerClip (default 2) distinct verified destinations.
    /// </summary>
    public sealed class CardBackupCoverageService
    {
        private static readonly object _fileLock = new();
        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
        private readonly string _storagePath;

        public CardBackupCoverageService(string? customStoragePath = null)
        {
            if (!string.IsNullOrWhiteSpace(customStoragePath))
            {
                _storagePath = customStoragePath;
            }
            else
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FilmrauschDITSuite");
                Directory.CreateDirectory(dir);
                _storagePath = Path.Combine(dir, "card_backup_coverage.json");
            }
        }

        public static string ComputeCardKey(string? hardwareSerial, string? volumeSerial, string? sourceRootPath)
        {
            string hw = (hardwareSerial ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(hw) && !string.Equals(hw, "00000000", StringComparison.OrdinalIgnoreCase))
                return "hw:" + hw.ToUpperInvariant();

            string vol = (volumeSerial ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(vol) && !string.Equals(vol, "00000000", StringComparison.OrdinalIgnoreCase))
                return "vol:" + vol.ToUpperInvariant();

            string root = Path.TrimEndingDirectorySeparator((sourceRootPath ?? string.Empty).Trim()).ToUpperInvariant();
            return "path:" + root;
        }

        public static string NormalizeRelPath(string? relPath)
            => (relPath ?? string.Empty).Trim().Replace('/', '\\').TrimStart('\\');

        public static string NormalizeDestRoot(string? destRoot)
        {
            if (string.IsNullOrWhiteSpace(destRoot)) return string.Empty;
            string clean = Path.TrimEndingDirectorySeparator(destRoot.Trim());
            // Group distinct backup destinations by volume root (e.g. D:\, E:\) or full folder root if on same volume
            try
            {
                string? drive = Path.GetPathRoot(clean);
                if (!string.IsNullOrWhiteSpace(drive) && clean.Length > drive.Length)
                    return clean.ToUpperInvariant();
                return clean.ToUpperInvariant();
            }
            catch
            {
                return clean.ToUpperInvariant();
            }
        }

        /// <summary>
        /// Records verified clips from a completed (or partially completed) offload into the persistent card ledger.
        /// </summary>
        public void RecordVerifiedOffload(
            string cardKey,
            string sourceRootPath,
            IEnumerable<TransferFileRecord> files,
            IReadOnlyList<string> destinationRoots)
        {
            if (string.IsNullOrWhiteSpace(cardKey) || files == null) return;

            var normalizedDests = (destinationRoots ?? Array.Empty<string>())
                .Select(NormalizeDestRoot)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            lock (_fileLock)
            {
                var db = LoadAllInternal();
                if (!db.TryGetValue(cardKey, out var cardRec))
                {
                    cardRec = new CardCoverageRecord { CardKey = cardKey };
                    db[cardKey] = cardRec;
                }

                bool changed = false;
                foreach (var f in files)
                {
                    if (!f.IsVerified) continue;

                    // Recover original relative path on the card (before any regex renaming!)
                    string rel = string.Empty;
                    if (!string.IsNullOrWhiteSpace(f.SourcePath) && !string.IsNullOrWhiteSpace(sourceRootPath))
                    {
                        try { rel = Path.GetRelativePath(sourceRootPath, f.SourcePath); } catch { }
                    }
                    if (string.IsNullOrWhiteSpace(rel) || rel.StartsWith("..", StringComparison.Ordinal))
                    {
                        rel = !string.IsNullOrWhiteSpace(f.OriginalFileName) ? f.OriginalFileName : f.RelativePath;
                    }
                    rel = NormalizeRelPath(rel);
                    if (string.IsNullOrWhiteSpace(rel)) continue;

                    long mtimeTicks = 0;
                    if (!string.IsNullOrWhiteSpace(f.SourcePath) && File.Exists(f.SourcePath))
                    {
                        try { mtimeTicks = File.GetLastWriteTimeUtc(f.SourcePath).Ticks; } catch { }
                    }

                    var clipDestRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var dp in f.DestinationPaths)
                    {
                        string? dir = Path.GetDirectoryName(dp);
                        string? match = normalizedDests.FirstOrDefault(r =>
                            dp.StartsWith(r, StringComparison.OrdinalIgnoreCase));
                        string key = !string.IsNullOrWhiteSpace(match) ? match : NormalizeDestRoot(dir);
                        if (!string.IsNullOrWhiteSpace(key))
                            clipDestRoots.Add(key);
                    }
                    if (clipDestRoots.Count == 0)
                    {
                        foreach (var r in normalizedDests) clipDestRoots.Add(r);
                    }

                    if (!cardRec.Clips.TryGetValue(rel, out var existing) ||
                        existing.SizeBytes != f.SizeBytes ||
                        (mtimeTicks > 0 && existing.LastWriteUtcTicks > 0 && existing.LastWriteUtcTicks != mtimeTicks))
                    {
                        existing = new BackedUpCardClip
                        {
                            RelativePath = rel,
                            SizeBytes = f.SizeBytes,
                            LastWriteUtcTicks = mtimeTicks,
                            HashValue = f.HashValue ?? string.Empty,
                            VerifiedDestinationRoots = clipDestRoots.ToList(),
                            LastVerifiedUtc = DateTime.UtcNow
                        };
                        cardRec.Clips[rel] = existing;
                        changed = true;
                    }
                    else
                    {
                        var merged = new HashSet<string>(existing.VerifiedDestinationRoots, StringComparer.OrdinalIgnoreCase);
                        int before = merged.Count;
                        foreach (var r in clipDestRoots) merged.Add(r);
                        existing.VerifiedDestinationRoots = merged.ToList();
                        if (!string.IsNullOrWhiteSpace(f.HashValue)) existing.HashValue = f.HashValue;
                        if (mtimeTicks > 0 && existing.LastWriteUtcTicks == 0) existing.LastWriteUtcTicks = mtimeTicks;
                        existing.LastVerifiedUtc = DateTime.UtcNow;
                        if (merged.Count != before) changed = true;
                    }
                }

                if (changed)
                {
                    cardRec.UpdatedUtc = DateTime.UtcNow;
                    SaveAllInternal(db);
                }
            }
        }

        public int GetClipBackupCount(string cardKey, string relativePath, long sizeBytes, long lastWriteUtcTicks)
        {
            if (string.IsNullOrWhiteSpace(cardKey)) return 0;
            string rel = NormalizeRelPath(relativePath);
            if (string.IsNullOrWhiteSpace(rel)) return 0;

            lock (_fileLock)
            {
                var db = LoadAllInternal();
                if (!db.TryGetValue(cardKey, out var cardRec)) return 0;
                return CountMatchingDestinations(cardRec, rel, sizeBytes, lastWriteUtcTicks);
            }
        }

        /// <summary>
        /// Evaluates full-card split-offload coverage and determines whether Fake-Format can safely unlock
        /// once the current offload completes and verifies all selected clips.
        /// </summary>
        public CardSplitCoverageSummary EvaluateSplitCoverage(
            string cardKey,
            IReadOnlyList<CardClipFingerprint> allNonIgnoredCardClips,
            IReadOnlySet<string> currentSelectionRelativePaths,
            IReadOnlyList<string> currentDestinationRoots,
            int requiredBackupsPerClip = 2)
        {
            int total = allNonIgnoredCardClips?.Count ?? 0;
            if (total == 0)
            {
                return new CardSplitCoverageSummary(0, 0, 0, 0, false, false, string.Empty);
            }

            int req = Math.Max(1, requiredBackupsPerClip);
            var currentNormDests = (currentDestinationRoots ?? Array.Empty<string>())
                .Select(NormalizeDestRoot)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var selectedNorm = new HashSet<string>(
                (currentSelectionRelativePaths ?? new HashSet<string>()).Select(NormalizeRelPath),
                StringComparer.OrdinalIgnoreCase);

            CardCoverageRecord? cardRec;
            lock (_fileLock)
            {
                var db = LoadAllInternal();
                db.TryGetValue(cardKey ?? string.Empty, out cardRec);
            }

            int alreadyBackedUp = 0;
            int coveredAfter = 0;

            foreach (var clip in allNonIgnoredCardClips!)
            {
                string rel = NormalizeRelPath(clip.RelativePath);
                var existingDests = GetMatchingDestinations(cardRec, rel, clip.SizeBytes, clip.LastWriteUtcTicks);

                if (existingDests.Count >= req)
                    alreadyBackedUp++;

                var projectedDests = new HashSet<string>(existingDests, StringComparer.OrdinalIgnoreCase);
                if (selectedNorm.Contains(rel))
                {
                    foreach (var d in currentNormDests)
                        projectedDests.Add(d);
                }

                if (projectedDests.Count >= req)
                    coveredAfter++;
            }

            int remainingAfter = Math.Max(0, total - coveredAfter);
            bool isFinalSplit = remainingAfter == 0;
            bool canUnlockFakeFormat = isFinalSplit && (alreadyBackedUp == total || currentNormDests.Count >= req || coveredAfter == total);

            string display;
            if (alreadyBackedUp == 0 && selectedNorm.Count == total)
            {
                display = string.Empty; // Ordinary full-card offload — no split-card banner needed
            }
            else if (isFinalSplit && canUnlockFakeFormat)
            {
                display = $"Final split offload — all {total}/{total} clips on card will be verified (≥{req}×) · Fake-Format unlocked";
            }
            else
            {
                int remainingNow = Math.Max(0, total - alreadyBackedUp);
                display = $"Card coverage: {alreadyBackedUp}/{total} clips verified (≥{req}×) · {remainingNow} remaining" +
                          (remainingAfter > 0 ? $" ({remainingAfter} still unbacked after this offload — Fake-Format locked)" : string.Empty);
            }

            return new CardSplitCoverageSummary(
                total,
                alreadyBackedUp,
                coveredAfter,
                remainingAfter,
                isFinalSplit,
                canUnlockFakeFormat,
                display);
        }

        /// <summary>
        /// Clears saved coverage for a card immediately after it is Fake-Formatted so future shoots start clean.
        /// </summary>
        public void ClearCardCoverage(string cardKey)
        {
            if (string.IsNullOrWhiteSpace(cardKey)) return;
            lock (_fileLock)
            {
                var db = LoadAllInternal();
                if (db.Remove(cardKey))
                    SaveAllInternal(db);
            }
        }

        private static int CountMatchingDestinations(CardCoverageRecord? cardRec, string rel, long sizeBytes, long lastWriteUtcTicks)
            => GetMatchingDestinations(cardRec, rel, sizeBytes, lastWriteUtcTicks).Count;

        private static HashSet<string> GetMatchingDestinations(CardCoverageRecord? cardRec, string rel, long sizeBytes, long lastWriteUtcTicks)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (cardRec == null || !cardRec.Clips.TryGetValue(rel, out var clip))
                return result;

            if (clip.SizeBytes != sizeBytes)
                return result;

            // Strict timestamp check: if both ticks are known and differ by > 2 seconds (FAT32 granularity), do NOT match!
            if (clip.LastWriteUtcTicks > 0 && lastWriteUtcTicks > 0 &&
                Math.Abs(clip.LastWriteUtcTicks - lastWriteUtcTicks) > TimeSpan.FromSeconds(2).Ticks)
            {
                return result;
            }

            foreach (var r in clip.VerifiedDestinationRoots)
            {
                if (!string.IsNullOrWhiteSpace(r)) result.Add(r);
            }
            return result;
        }

        private Dictionary<string, CardCoverageRecord> LoadAllInternal()
        {
            try
            {
                if (!File.Exists(_storagePath))
                    return new Dictionary<string, CardCoverageRecord>(StringComparer.OrdinalIgnoreCase);

                string json = File.ReadAllText(_storagePath);
                var raw = JsonSerializer.Deserialize<Dictionary<string, CardCoverageRecord>>(json);
                var dict = new Dictionary<string, CardCoverageRecord>(StringComparer.OrdinalIgnoreCase);
                if (raw != null)
                {
                    foreach (var kv in raw)
                    {
                        var rec = kv.Value ?? new CardCoverageRecord { CardKey = kv.Key };
                        rec.Clips = new Dictionary<string, BackedUpCardClip>(rec.Clips ?? new(), StringComparer.OrdinalIgnoreCase);
                        dict[kv.Key] = rec;
                    }
                }
                return dict;
            }
            catch
            {
                return new Dictionary<string, CardCoverageRecord>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private void SaveAllInternal(Dictionary<string, CardCoverageRecord> db)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_storagePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = $"{_storagePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(db, JsonOpts));
                File.Move(tmp, _storagePath, overwrite: true);
            }
            catch { }
        }
    }
}
