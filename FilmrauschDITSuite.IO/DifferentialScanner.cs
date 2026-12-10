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

        public string[] IgnorePatterns { get; init; } = Array.Empty<string>();

        public string ProxyMode { get; init; } = "Standard (Sync Everything)";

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
            // Level 1: Global Excludes
            string[] effective = ParseCsvList(globalSettings?.GlobalIgnores);

            // Level 2: Project Excludes (if profile is linked to a project)
            if (project != null)
            {
                effective = project.ExcludeMode == ExcludeRuleMode.Override
                    ? ParseCsvList(project.CustomIgnores)
                    : ParseCsvList(string.Join(",", effective), project.CustomIgnores);
            }

            // Level 3: Per-Sync Profile Excludes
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
            // Skip Hidden, System, and ReparsePoints (symlinks/NTFS junctions) to prevent
            // infinite directory cycles and out-of-sandbox symlink traversal.
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };

        public Dictionary<string, FileState> ScanDirectory(string rootPath, string[] heavyExtensions)
            => ScanDirectory(rootPath, new ScannerOptions { HeavyExtensions = heavyExtensions });

        // 1. Scans a folder tree with safe directory pruning, ignore matching, and proxy classification
        public Dictionary<string, FileState> ScanDirectory(string rootPath, ScannerOptions options)
        {
            var state = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(rootPath)) return state;

            var rootDir = new DirectoryInfo(rootPath);
            if (!rootDir.Exists) return state;

            var heavySet = new HashSet<string>(
                options.HeavyExtensions.Select(ext => ext.StartsWith('.') ? ext : "." + ext),
                StringComparer.OrdinalIgnoreCase);

            bool proxiesOnly = options.ProxyMode.Contains("Proxies Only", StringComparison.OrdinalIgnoreCase);
            bool excludeHeavy = options.ProxyMode.Contains("Exclude Heavy", StringComparison.OrdinalIgnoreCase);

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
                    if (info.Name.EndsWith(".pingpong-temp", StringComparison.OrdinalIgnoreCase)) continue;

                    string relativePath = Path.GetRelativePath(rootDir.FullName, info.FullName);
                    if (ShouldIgnore(info.Name, relativePath, options.IgnorePatterns)) continue;

                    if (info is DirectoryInfo subDir)
                    {
                        pendingDirs.Push(subDir);

                        if (!proxiesOnly)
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
                        var classification = ClassifyFile(relativePath, fileInfo.Extension, heavySet);

                        if (proxiesOnly && classification != FileClassification.Proxy) continue;
                        if (excludeHeavy && classification == FileClassification.Heavy) continue;

                        if (proxiesOnly)
                        {
                            EnsureAncestorDirectories(rootDir.FullName, relativePath, state);
                        }

                        state[relativePath] = new FileState
                        {
                            RelativePath = relativePath,
                            IsDirectory = false,
                            Size = fileInfo.Length,
                            LastModifiedUtc = fileInfo.LastWriteTimeUtc.ToString("O"),
                            Classification = classification
                        };
                    }
                }
            }

            return state;
        }

        // 2. Compares Side A and Side B to generate the Pending Sync Tasks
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
                    if (fileA.Fingerprint != fileB.Fingerprint)
                    {
                        var timeA = DateTime.Parse(fileA.LastModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                        var timeB = DateTime.Parse(fileB.LastModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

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

            // Order directories first (shallowest to deepest), then files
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

        private static FileClassification ClassifyFile(string relativePath, string extension, HashSet<string> heavySet)
        {
            if (IsProxyPath(relativePath))
                return FileClassification.Proxy;

            if (!string.IsNullOrEmpty(extension) && heavySet.Contains(extension))
                return FileClassification.Heavy;

            return FileClassification.Standard;
        }

        private static bool IsProxyPath(string relativePath)
        {
            var segments = relativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            // Check directory segments (for a file path, all segments except the last; for a dir path, any segment)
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
