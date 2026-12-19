using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FilmrauschDITSuite.IO.Offload
{
    public enum CardBackupCheckState
    {
        NoDestinations,
        NotBackedUp,
        PartiallyBackedUp,
        FullyBackedUp
    }

    public sealed class CameraCardDetectionResult
    {
        public string Brand { get; init; } = string.Empty;
        public string Model { get; init; } = string.Empty;
        public string SuggestedCameraName { get; init; } = string.Empty;
        public bool IsReadOnly { get; init; }
        public string ReadOnlyWarning { get; init; } = string.Empty;

        public string DisplayLabel => string.IsNullOrWhiteSpace(Brand)
            ? "Generic Media Card"
            : (string.IsNullOrWhiteSpace(Model) ? Brand : $"{Brand} — {Model}");
    }

    public sealed class CardBackupCheckResult
    {
        public CardBackupCheckState State { get; init; } = CardBackupCheckState.NotBackedUp;
        public int TotalSourceFiles { get; init; }
        public int MatchedFiles { get; init; }
        public List<string> MatchedDestinations { get; init; } = new();
        public string SummaryMessage { get; init; } = string.Empty;

        public string BadgeColor => State switch
        {
            CardBackupCheckState.FullyBackedUp => "#10B981",
            CardBackupCheckState.PartiallyBackedUp => "#F59E0B",
            CardBackupCheckState.NotBackedUp => "#9EC3E8",
            _ => "#71717A"
        };
    }

    /// <summary>
    /// Inspects dropped camera cards to auto-detect camera brand/model, read-only lock status,
    /// and whether the card's clips have already been backed up to the project's offload drives.
    /// </summary>
    public static class CameraCardDetector
    {
        public static CameraCardDetectionResult DetectCard(string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
                return new CameraCardDetectionResult();

            string brand = string.Empty;
            string model = string.Empty;
            string suggestedCam = string.Empty;

            try
            {
                var topDirs = Directory.EnumerateDirectories(sourcePath)
                    .Select(d => Path.GetFileName(d))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var sampleFiles = EnumerateSampleFiles(sourcePath, maxFiles: 120);
                var exts = sampleFiles.Select(f => Path.GetExtension(f).ToLowerInvariant()).ToHashSet();
                var names = sampleFiles.Select(f => Path.GetFileName(f)).ToList();

                // 1. ARRI (Alexa / Alexa Mini / Alexa 35 / Amira)
                if (topDirs.Contains("ARRI") || exts.Contains(".ari") || exts.Contains(".arx") ||
                    names.Any(n => n.EndsWith(".ale", StringComparison.OrdinalIgnoreCase) && n.Contains("ARRI", StringComparison.OrdinalIgnoreCase)))
                {
                    brand = "ARRI";
                    model = exts.Contains(".arx") ? "ALEXA 35 / Mini LF (ARRIRAW)" : "ALEXA / AMIRA";
                    suggestedCam = "ARRI";
                }
                // 2. RED (REDCODE RAW)
                else if (exts.Contains(".r3d") || topDirs.Any(d => d.EndsWith(".RDM", StringComparison.OrdinalIgnoreCase)))
                {
                    brand = "RED";
                    model = "V-RAPTOR / KOMODO / DSMC (R3D)";
                    suggestedCam = "RED";
                }
                // 3. Blackmagic Design (BRAW)
                else if (exts.Contains(".braw"))
                {
                    brand = "Blackmagic Design";
                    model = "URSA / Pocket / PYXIS (BRAW)";
                    suggestedCam = "BMD";
                }
                // 4. Sony Cinema Line (FX6 / FX9 / FX3 / Venice / XDCAM)
                else if (topDirs.Contains("XDROOT") || topDirs.Contains("PROAV") ||
                         Directory.Exists(Path.Combine(sourcePath, "PRIVATE", "M4ROOT")))
                {
                    brand = "Sony";
                    model = topDirs.Contains("XDROOT") ? "VENICE / FX9 / FX6 (XAVC)" : "FX3 / FX30 / Alpha (M4ROOT)";
                    suggestedCam = "Sony";
                }
                // 5. Panasonic P2 / VariCam
                else if (topDirs.Contains("CONTENTS") && Directory.Exists(Path.Combine(sourcePath, "CONTENTS", "VIDEO")))
                {
                    brand = "Panasonic";
                    model = "VariCam / EVA1 / P2";
                    suggestedCam = "Pana";
                }
                // 6. Canon Cinema EOS
                else if (exts.Contains(".crm") ||
                         Directory.Exists(Path.Combine(sourcePath, "CONTENTS", "CLIPS001")) ||
                         (topDirs.Contains("DCIM") && Directory.EnumerateDirectories(Path.Combine(sourcePath, "DCIM")).Any(d => Path.GetFileName(d).Contains("CANON", StringComparison.OrdinalIgnoreCase))))
                {
                    brand = "Canon";
                    model = exts.Contains(".crm") ? "Cinema EOS (CRM RAW)" : "Cinema EOS / XF";
                    suggestedCam = "Canon";
                }
                // 7. DJI (Inspire / Mavic / Ronin 4D)
                else if (names.Any(n => n.StartsWith("DJI_", StringComparison.OrdinalIgnoreCase)))
                {
                    brand = "DJI";
                    model = "Drone / Ronin 4D";
                    suggestedCam = "Drone";
                }
                // 8. Location Sound (Sound Devices / Zoom)
                else if (exts.Contains(".wav") && !exts.Contains(".mov") && !exts.Contains(".mp4") && !exts.Contains(".mxf"))
                {
                    brand = "Audio Recorder";
                    model = "Sound Devices / Zoom (Broadcast WAV)";
                    suggestedCam = "Sound";
                }
            }
            catch { }

            bool isReadOnly = CheckSourceReadOnly(sourcePath);
            string roWarn = isReadOnly
                ? "Source card is READ-ONLY / write-protected (safe for ingest, but Fake-Format cannot write to a locked card)."
                : string.Empty;

            return new CameraCardDetectionResult
            {
                Brand = brand,
                Model = model,
                SuggestedCameraName = suggestedCam,
                IsReadOnly = isReadOnly,
                ReadOnlyWarning = roWarn
            };
        }

        /// <summary>
        /// Checks whether the dropped source card's files already exist (matching filename + exact byte size)
        /// inside the project's backup destinations. Runs automatically whenever a card is dropped!
        /// </summary>
        public static CardBackupCheckResult CheckIfCardAlreadyBackedUp(string sourcePath, IEnumerable<string> destinationRoots)
        {
            var onlineDests = destinationRoots
                .Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (onlineDests.Count == 0)
            {
                return new CardBackupCheckResult
                {
                    State = CardBackupCheckState.NoDestinations,
                    SummaryMessage = "Add project backup destinations to enable automatic duplicate-card checks."
                };
            }

            var srcSignatureMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in EnumerateSampleFiles(sourcePath, maxFiles: 100_000))
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Length <= 0) continue;
                    string rel = Path.GetRelativePath(sourcePath, f).Replace('\\', '/');
                    string key = $"{rel}|{fi.Length}";
                    srcSignatureMap[key] = fi.Length;
                }
                catch { }
            }

            if (srcSignatureMap.Count == 0)
            {
                return new CardBackupCheckResult
                {
                    State = CardBackupCheckState.NotBackedUp,
                    SummaryMessage = "No media files found on source card."
                };
            }

            // Build secondary filename+size lookup so renamed/restructured backups still match accurately
            var srcNameSizeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in srcSignatureMap.Keys)
            {
                int sep = k.IndexOf('|');
                string relPart = sep >= 0 ? k[..sep] : k;
                string lenPart = sep >= 0 ? k[(sep + 1)..] : "0";
                string nsKey = $"{Path.GetFileName(relPart)}|{lenPart}";
                srcNameSizeCounts[nsKey] = srcNameSizeCounts.TryGetValue(nsKey, out int c) ? c + 1 : 1;
            }

            int bestMatches = 0;
            var matchedDests = new List<string>();

            foreach (var dest in onlineDests)
            {
                int foundHere = 0;
                var remainingCounts = new Dictionary<string, int>(srcNameSizeCounts, StringComparer.OrdinalIgnoreCase);

                foreach (var df in EnumerateSampleFiles(dest, maxFiles: 250_000))
                {
                    try
                    {
                        var fi = new FileInfo(df);
                        string key = $"{fi.Name}|{fi.Length}";
                        if (remainingCounts.TryGetValue(key, out int rem) && rem > 0)
                        {
                            remainingCounts[key] = rem - 1;
                            foundHere++;
                            if (foundHere == srcSignatureMap.Count) break;
                        }
                    }
                    catch { }
                }

                if (foundHere > bestMatches) bestMatches = foundHere;
                if (foundHere == srcSignatureMap.Count)
                {
                    matchedDests.Add(dest);
                }
            }

            if (matchedDests.Count == onlineDests.Count)
            {
                return new CardBackupCheckResult
                {
                    State = CardBackupCheckState.FullyBackedUp,
                    TotalSourceFiles = srcSignatureMap.Count,
                    MatchedFiles = srcSignatureMap.Count,
                    MatchedDestinations = matchedDests,
                    SummaryMessage = $"✓ ALREADY BACKED UP — All {srcSignatureMap.Count} file(s) already exist on all {matchedDests.Count} destination(s)!"
                };
            }

            if (bestMatches > 0)
            {
                return new CardBackupCheckResult
                {
                    State = CardBackupCheckState.PartiallyBackedUp,
                    TotalSourceFiles = srcSignatureMap.Count,
                    MatchedFiles = bestMatches,
                    MatchedDestinations = matchedDests,
                    SummaryMessage = $"⚠ PARTIALLY BACKED UP — {bestMatches}/{srcSignatureMap.Count} file(s) found on {matchedDests.Count}/{onlineDests.Count} full target(s)."
                };
            }

            return new CardBackupCheckResult
            {
                State = CardBackupCheckState.NotBackedUp,
                TotalSourceFiles = srcSignatureMap.Count,
                MatchedFiles = 0,
                SummaryMessage = $"NEW CARD — 0 of {srcSignatureMap.Count} file(s) found in project backup destinations."
            };
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
        private static extern bool GetVolumeInformation(
            string lpRootPathName,
            System.Text.StringBuilder? lpVolumeNameBuffer, int nVolumeNameSize,
            out uint lpVolumeSerialNumber,
            out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            System.Text.StringBuilder? lpFileSystemNameBuffer, int nFileSystemNameSize);

        private const uint FILE_READ_ONLY_VOLUME = 0x00080000;

        /// <summary>
        /// Purely non-destructive read-only check: NEVER writes probe files onto source camera cards!
        /// </summary>
        private static bool CheckSourceReadOnly(string sourcePath)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    string? root = Path.GetPathRoot(Path.GetFullPath(sourcePath));
                    if (!string.IsNullOrEmpty(root))
                    {
                        if (!root.EndsWith("\\")) root += "\\";
                        if (GetVolumeInformation(root, null, 0, out _, out _, out uint flags, null, 0) &&
                            (flags & FILE_READ_ONLY_VOLUME) != 0)
                        {
                            return true;
                        }
                    }
                }
                var di = new DirectoryInfo(sourcePath);
                return di.Exists && di.Attributes.HasFlag(FileAttributes.ReadOnly);
            }
            catch
            {
                return false;
            }
        }

        private static List<string> EnumerateSampleFiles(string root, int maxFiles)
        {
            var results = new List<string>();
            var stack = new Stack<string>();
            stack.Push(root);

            while (stack.Count > 0 && results.Count < maxFiles)
            {
                string dir = stack.Pop();
                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); }
                catch { continue; }

                foreach (var sd in subDirs)
                {
                    string name = Path.GetFileName(sd);
                    if (string.Equals(name, "ascmhl", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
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

                foreach (var f in files)
                {
                    results.Add(f);
                    if (results.Count >= maxFiles) break;
                }
            }

            return results;
        }
    }
}
