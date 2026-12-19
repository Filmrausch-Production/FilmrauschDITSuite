using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO
{
    public sealed class ScannerOptions
    {
        public string[] HeavyExtensions { get; init; } =
        {
            ".braw", ".r3d", ".mxf", ".ari", ".cri", ".crm", ".arx", ".nev"
        };

        public string[] AmbiguousVideoExtensions { get; init; } =
        {
            ".mov", ".mp4", ".mkv", ".avi", ".m4v"
        };

        public string[] IgnorePatterns { get; init; } = Array.Empty<string>();

        // 3 Modular Content Toggles (replaces legacy ProxyMode dropdown)
        public bool IncludeHeavyMedia { get; init; } = true;
        public bool IncludeProxies { get; init; } = true;
        public bool IncludeOtherFiles { get; init; } = true;

        // Legacy ProxyMode string still supported for backwards-compatible callers
        public string ProxyMode { get; init; } = "Standard (Sync Everything)";

        // Smart Bitrate threshold (Mbps): ambiguous .mov/.mp4 > threshold => Heavy, <= threshold => Proxy
        public double BitrateThresholdMbps { get; init; } = 12.0;

        // Optional baseline bitrate cache + ffprobe callback (only invoked when IncludeHeavyMedia != IncludeProxies)
        public Dictionary<string, FileStateEntity>? CachedBaseline { get; init; }
        public Func<string, double?>? BitrateProber { get; init; }

        public static string[] ParseCsvList(params string?[] csvInputs)
        {
            var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var csv in csvInputs)
            {
                if (string.IsNullOrWhiteSpace(csv)) continue;
                foreach (var raw in csv.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        items.Add(raw);
                    }
                }
            }
            return items.ToArray();
        }

        /// <summary>
        /// Resolves the 3-tier exclude cascade: Global Settings -> Project (InheritAndAdd or Override) -> SyncProfile (InheritAndAdd or Override).
        /// </summary>
        public static string[] ResolveEffectiveIgnores(AppSettings globalSettings, DitProject? project, SyncProfile? profile)
        {
            string[] effective = ParseCsvList(globalSettings?.GlobalIgnores);

            if (project != null)
            {
                effective = project.ExcludeMode == ExcludeRuleMode.Override
                    ? ParseCsvList(project.CustomIgnores)
                    : ParseCsvList(string.Join(",", effective), project.CustomIgnores);
            }

            if (profile != null)
            {
                effective = profile.IgnoreMode == ExcludeRuleMode.Override
                    ? ParseCsvList(profile.Ignore)
                    : ParseCsvList(string.Join(",", effective), profile.Ignore);
            }

            return effective;
        }
    }

    public class DifferentialScanner
    {
        private static readonly HashSet<string> BuiltInIgnoredNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pingpong-sync-id",
            ".filmrausch-sync-id",
            ".filmrausch-sync-undo",
            "ascmhl",
            "$RECYCLE.BIN",
            "System Volume Information",
            ".Spotlight-V100",
            ".fseventsd",
            ".Trashes"
        };

        private static readonly EnumerationOptions SafeSingleLevelOptions = new()
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };

        public Dictionary<string, FileState> ScanDirectory(string rootPath, string[] heavyExtensions)
            => ScanDirectory(rootPath, new ScannerOptions { HeavyExtensions = heavyExtensions });

        public Dictionary<string, FileState> ScanDirectory(string rootPath, ScannerOptions options)
        {
            var state = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(rootPath)) return state;

            var rootDir = new DirectoryInfo(rootPath);
            if (!rootDir.Exists) return state;

            var heavySet = new HashSet<string>(
                options.HeavyExtensions.Select(ext => ext.StartsWith('.') ? ext : "." + ext),
                StringComparer.OrdinalIgnoreCase);

            var ambiguousVideoSet = new HashSet<string>(
                options.AmbiguousVideoExtensions.Select(ext => ext.StartsWith('.') ? ext : "." + ext),
                StringComparer.OrdinalIgnoreCase);

            // Resolve effective booleans (respecting legacy ProxyMode string if booleans are all default true)
            bool incHeavy = options.IncludeHeavyMedia;
            bool incProxy = options.IncludeProxies;
            bool incOther = options.IncludeOtherFiles;

            if (incHeavy && incProxy && incOther && !string.IsNullOrWhiteSpace(options.ProxyMode))
            {
                if (options.ProxyMode.Contains("Proxies Only", StringComparison.OrdinalIgnoreCase))
                {
                    incHeavy = false; incProxy = true; incOther = false;
                }
                else if (options.ProxyMode.Contains("Exclude Heavy", StringComparison.OrdinalIgnoreCase))
                {
                    incHeavy = false; incProxy = true; incOther = true;
                }
            }

            bool isSelectiveFilter = !(incHeavy && incProxy && incOther);
            bool needBitrateDisambiguation = (incHeavy != incProxy) && options.BitrateProber != null;

            var pendingDirs = new Stack<DirectoryInfo>();
            pendingDirs.Push(rootDir);

            while (pendingDirs.Count > 0)
            {
                var currentDir = pendingDirs.Pop();

                IEnumerable<FileSystemInfo> children;
                try
                {
                    children = currentDir.EnumerateFileSystemInfos("*", SafeSingleLevelOptions);
                }
                catch
                {
                    continue;
                }

                foreach (var info in children)
                {
                    if (BuiltInIgnoredNames.Contains(info.Name)) continue;
                    if (info.Name.EndsWith(".pingpong-temp", StringComparison.OrdinalIgnoreCase) ||
                        info.Name.EndsWith(".offload-temp", StringComparison.OrdinalIgnoreCase) ||
                        info.Name.EndsWith(".cloud-temp", StringComparison.OrdinalIgnoreCase) ||
                        info.Name.Contains(".fr_proxy_tmp", StringComparison.OrdinalIgnoreCase) ||
                        info.Name.StartsWith(".fr_ro_probe_", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string relativePath = Path.GetRelativePath(rootDir.FullName, info.FullName);
                    if (ShouldIgnore(info.Name, relativePath, options.IgnorePatterns)) continue;

                    if (info is DirectoryInfo subDir)
                    {
                        pendingDirs.Push(subDir);

                        if (!isSelectiveFilter)
                        {
                            state[relativePath] = new FileState
                            {
                                RelativePath = relativePath,
                                IsDirectory = true,
                                Size = 0,
                                LastModifiedUtc = subDir.LastWriteTimeUtc.ToString("O"),
                                Classification = IsProxyPath(relativePath) ? FileClassification.Proxy : FileClassification.Standard
                            };
                        }
                    }
                    else if (info is FileInfo fileInfo)
                    {
                        var (classification, bitrateMbps) = ClassifyFile(
                            fileInfo,
                            relativePath,
                            heavySet,
                            ambiguousVideoSet,
                            needBitrateDisambiguation,
                            options);

                        bool keep = classification switch
                        {
                            FileClassification.Heavy => incHeavy,
                            FileClassification.Proxy => incProxy,
                            _ => incOther
                        };

                        if (!keep) continue;

                        if (isSelectiveFilter)
                        {
                            EnsureAncestorDirectories(rootDir.FullName, relativePath, state);
                        }

                        state[relativePath] = new FileState
                        {
                            RelativePath = relativePath,
                            IsDirectory = false,
                            Size = fileInfo.Length,
                            LastModifiedUtc = fileInfo.LastWriteTimeUtc.ToString("O"),
                            Classification = classification,
                            BitrateMbps = bitrateMbps
                        };
                    }
                }
            }

            return state;
        }

        public List<PendingSyncTask> CalculateSyncQueue(
            Dictionary<string, FileState> stateA,
            Dictionary<string, FileState> stateB)
        {
            var queue = new List<PendingSyncTask>();
            var allPaths = new HashSet<string>(stateA.Keys.Concat(stateB.Keys), StringComparer.OrdinalIgnoreCase);

            foreach (var path in allPaths)
            {
                bool inA = stateA.TryGetValue(path, out var fileA);
                bool inB = stateB.TryGetValue(path, out var fileB);

                if (inA && !inB)
                {
                    queue.Add(new PendingSyncTask
                    {
                        Action = SyncActionType.CopyAToB,
                        RelativePath = path,
                        IsDirectory = fileA!.IsDirectory,
                        Weight = fileA.IsDirectory ? 0 : Math.Max(fileA.Size, 1)
                    });
                }
                else if (inB && !inA)
                {
                    queue.Add(new PendingSyncTask
                    {
                        Action = SyncActionType.CopyBToA,
                        RelativePath = path,
                        IsDirectory = fileB!.IsDirectory,
                        Weight = fileB.IsDirectory ? 0 : Math.Max(fileB.Size, 1)
                    });
                }
                else if (inA && inB && !fileA!.IsDirectory && !fileB!.IsDirectory)
                {
                    var timeA = DateTime.Parse(fileA.LastModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
                    var timeB = DateTime.Parse(fileB.LastModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
                    bool sizeDiffers = fileA.Size != fileB.Size;
                    bool timeDiffers = Math.Abs((timeA - timeB).TotalSeconds) > 2.1;

                    if (sizeDiffers || timeDiffers)
                    {
                        queue.Add(new PendingSyncTask
                        {
                            Action = timeA >= timeB ? SyncActionType.CopyAToB : SyncActionType.CopyBToA,
                            RelativePath = path,
                            IsDirectory = false,
                            Weight = timeA >= timeB ? Math.Max(fileA.Size, 1) : Math.Max(fileB.Size, 1)
                        });
                    }
                }
            }

            return queue
                .OrderByDescending(t => t.IsDirectory)
                .ThenBy(t => t.RelativePath.Length)
                .ToList();
        }

        private static bool ShouldIgnore(string entryName, string relativePath, string[] patterns)
        {
            if (patterns.Length == 0) return false;

            foreach (var pattern in patterns)
            {
                if (pattern.Contains('/') || pattern.Contains('\\'))
                {
                    string normalizedRel = relativePath.Replace('\\', '/');
                    string normalizedPat = pattern.Replace('\\', '/').Trim('/');
                    if (FileSystemName.MatchesSimpleExpression(normalizedPat, normalizedRel, ignoreCase: true))
                        return true;
                }
                else
                {
                    if (FileSystemName.MatchesSimpleExpression(pattern, entryName, ignoreCase: true))
                        return true;
                }
            }

            return false;
        }

        private static (FileClassification Classification, double? BitrateMbps) ClassifyFile(
            FileInfo fileInfo,
            string relativePath,
            HashSet<string> heavySet,
            HashSet<string> ambiguousVideoSet,
            bool needBitrateDisambiguation,
            ScannerOptions options)
        {
            // Fast path 1: Explicit Proxy folder or *_Proxy.* naming convention
            if (IsProxyPath(relativePath) || IsProxyFileName(fileInfo.Name))
                return (FileClassification.Proxy, null);

            // Fast path 2: Known cinema RAW / heavy extensions
            if (!string.IsNullOrEmpty(fileInfo.Extension) && heavySet.Contains(fileInfo.Extension))
                return (FileClassification.Heavy, null);

            // Smart Bitrate path: Ambiguous .mov / .mp4 / .mkv outside \Proxy\ when Heavy vs. Proxy filtering is active
            if (needBitrateDisambiguation &&
                !string.IsNullOrEmpty(fileInfo.Extension) &&
                ambiguousVideoSet.Contains(fileInfo.Extension))
            {
                double? bitrate = TryGetCachedBitrate(relativePath, fileInfo, options.CachedBaseline)
                                  ?? options.BitrateProber?.Invoke(fileInfo.FullName);

                if (bitrate.HasValue)
                {
                    return (bitrate.Value > options.BitrateThresholdMbps
                        ? FileClassification.Heavy
                        : FileClassification.Proxy, bitrate);
                }
            }

            return (FileClassification.Standard, null);
        }

        private static double? TryGetCachedBitrate(string relativePath, FileInfo fileInfo, Dictionary<string, FileStateEntity>? cachedBaseline)
        {
            if (cachedBaseline == null || !cachedBaseline.TryGetValue(relativePath, out var entry))
                return null;

            if (!entry.CachedBitrateMbps.HasValue || entry.Size != fileInfo.Length)
                return null;

            var baseUtc = entry.LastModified.Kind == DateTimeKind.Utc
                ? entry.LastModified
                : entry.LastModified.ToUniversalTime();

            return Math.Abs((fileInfo.LastWriteTimeUtc - baseUtc).TotalSeconds) <= 2.1
                ? entry.CachedBitrateMbps
                : null;
        }

        private static bool IsProxyFileName(string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            return stem.EndsWith("_proxy", StringComparison.OrdinalIgnoreCase) ||
                   stem.EndsWith("-proxy", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsProxyPath(string relativePath)
        {
            var segments = relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i].Equals("Proxy", StringComparison.OrdinalIgnoreCase) ||
                    segments[i].Equals("Proxies", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static void EnsureAncestorDirectories(string rootFullName, string fileRelativePath, Dictionary<string, FileState> state)
        {
            string? dirRel = Path.GetDirectoryName(fileRelativePath);
            while (!string.IsNullOrEmpty(dirRel))
            {
                if (!state.ContainsKey(dirRel))
                {
                    var fullDir = new DirectoryInfo(Path.Combine(rootFullName, dirRel));
                    state[dirRel] = new FileState
                    {
                        RelativePath = dirRel,
                        IsDirectory = true,
                        Size = 0,
                        LastModifiedUtc = fullDir.Exists ? fullDir.LastWriteTimeUtc.ToString("O") : DateTime.UtcNow.ToString("O"),
                        Classification = IsProxyPath(dirRel) ? FileClassification.Proxy : FileClassification.Standard
                    };
                }
                dirRel = Path.GetDirectoryName(dirRel);
            }
        }
    }
}
