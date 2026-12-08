using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO
{
    public class DifferentialScanner
    {
        // 1. Scans a folder tree and builds a fast dictionary of its state
        public Dictionary<string, FileState> ScanDirectory(string rootPath, string[] heavyExtensions)
        {
            var state = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
            var dirInfo = new DirectoryInfo(rootPath);

            if (!dirInfo.Exists) return state;

            // EnumerateFileSystemInfos is highly optimized in .NET
            foreach (var info in dirInfo.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                // Ignore system/hidden files and PingPong metadata files
                if (info.Name == ".pingpong-sync-id" || info.Name == "ascmhl") continue;
                if ((info.Attributes & FileAttributes.Hidden) == FileAttributes.Hidden) continue;
                if ((info.Attributes & FileAttributes.System) == FileAttributes.System) continue;

                // Extract the relative path (e.g., "Day01/CamA/clip.braw")
                string relativePath = info.FullName.Substring(rootPath.Length).TrimStart(Path.DirectorySeparatorChar);

                if (info is DirectoryInfo)
                {
                    state[relativePath] = new FileState
                    {
                        RelativePath = relativePath,
                        IsDirectory = true,
                        Size = 0,
                        LastModifiedUtc = info.LastWriteTimeUtc.ToString("O"),
                        Classification = FileClassification.Standard
                    };
                }
                else if (info is FileInfo fileInfo)
                {
                    var classification = FileClassification.Standard;
                    string parentName = fileInfo.Directory?.Name ?? "";

                    // Identify Proxies and Heavy RAW files
                    if (parentName.Equals("Proxy", StringComparison.OrdinalIgnoreCase))
                    {
                        classification = FileClassification.Proxy;
                    }
                    else if (heavyExtensions.Contains(fileInfo.Extension.ToLower()))
                    {
                        classification = FileClassification.Heavy;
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
            return state;
        }

        // 2. Compares Side A and Side B to generate the Pending Sync Tasks
        public List<PendingSyncTask> CalculateSyncQueue(
            Dictionary<string, FileState> stateA,
            Dictionary<string, FileState> stateB)
        {
            var queue = new List<PendingSyncTask>();

            // Combine all unique paths from both drives using a HashSet
            var allPaths = new HashSet<string>(stateA.Keys.Concat(stateB.Keys), StringComparer.OrdinalIgnoreCase);

            foreach (var path in allPaths)
            {
                bool inA = stateA.TryGetValue(path, out var fileA);
                bool inB = stateB.TryGetValue(path, out var fileB);

                if (inA && !inB)
                {
                    // Exists in A, missing in B -> Copy A to B
                    queue.Add(new PendingSyncTask { Action = SyncActionType.CopyAToB, RelativePath = path, IsDirectory = fileA!.IsDirectory, Weight = Math.Max(fileA.Size, 1024) });
                }
                else if (inB && !inA)
                {
                    // Exists in B, missing in A -> Copy B to A
                    queue.Add(new PendingSyncTask { Action = SyncActionType.CopyBToA, RelativePath = path, IsDirectory = fileB!.IsDirectory, Weight = Math.Max(fileB.Size, 1024) });
                }
                else if (inA && inB)
                {
                    // Exists in both: Check if the fingerprints match
                    if (fileA!.Fingerprint != fileB!.Fingerprint)
                    {
                        // If A is newer, overwrite B
                        if (DateTime.Parse(fileA.LastModifiedUtc) > DateTime.Parse(fileB.LastModifiedUtc))
                        {
                            queue.Add(new PendingSyncTask { Action = SyncActionType.CopyAToB, RelativePath = path, IsDirectory = fileA.IsDirectory, Weight = Math.Max(fileA.Size, 1024) });
                        }
                        // If B is newer, overwrite A
                        else
                        {
                            queue.Add(new PendingSyncTask { Action = SyncActionType.CopyBToA, RelativePath = path, IsDirectory = fileB.IsDirectory, Weight = Math.Max(fileB.Size, 1024) });
                        }
                    }
                }
            }

            // Order the queue so Directories are created BEFORE Files are copied into them
            return queue.OrderByDescending(t => t.IsDirectory).ToList();
        }
    }
}