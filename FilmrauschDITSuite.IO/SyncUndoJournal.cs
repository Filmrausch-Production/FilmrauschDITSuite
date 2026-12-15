using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FilmrauschDITSuite.IO
{
    public enum SyncUndoKind
    {
        DeletedFile,
        OverwrittenFile,
        CreatedFile,
        MovedFile,
        MovedDirectory,
        CreatedDirectory,
        DeletedDirectory
    }

    public sealed record SyncUndoEntry(
        SyncUndoKind Kind,
        string PrimaryPath,
        string SecondaryPath = "");

    /// <summary>
    /// Crash-safe, zero-extra-space transactional undo journal for Multi-Folder Sync runs.
    /// Deleted and overwritten files are moved (O(1) on the same volume) into a hidden per-run
    /// staging folder (.filmrausch-sync-undo\&lt;runId&gt;\) on each peer drive.
    /// - If the sync completes normally: CleanupStaging() permanently purges the temp folder.
    /// - If the sync is aborted: the user is prompted to UndoAll() (restoring every deleted/overwritten
    ///   file and reverting copies/moves) or Discard (CleanupStaging()).
    /// </summary>
    public sealed class SyncUndoJournal
    {
        public const string UndoFolderName = ".filmrausch-sync-undo";

        private readonly object _lock = new();
        private readonly List<SyncUndoEntry> _entries = new();
        private readonly HashSet<string> _stagingRunDirs = new(StringComparer.OrdinalIgnoreCase);

        public string RunId { get; } = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_") + Guid.NewGuid().ToString("N")[..6];
        public string ProfileId { get; }
        public string ProfileName { get; }

        public SyncUndoJournal(string profileId, string profileName)
        {
            ProfileId = profileId ?? string.Empty;
            ProfileName = profileName ?? "Sync";
        }

        public bool HasChanges
        {
            get { lock (_lock) return _entries.Count > 0; }
        }

        public int DeletedFilesCount { get { lock (_lock) return _entries.Count(e => e.Kind == SyncUndoKind.DeletedFile); } }
        public int OverwrittenFilesCount { get { lock (_lock) return _entries.Count(e => e.Kind == SyncUndoKind.OverwrittenFile); } }
        public int CreatedFilesCount { get { lock (_lock) return _entries.Count(e => e.Kind == SyncUndoKind.CreatedFile); } }
        public int MovedItemsCount { get { lock (_lock) return _entries.Count(e => e.Kind is SyncUndoKind.MovedFile or SyncUndoKind.MovedDirectory); } }

        public string SummaryText
        {
            get
            {
                var parts = new List<string>();
                int del = DeletedFilesCount;
                int ovr = OverwrittenFilesCount;
                int crt = CreatedFilesCount;
                int mov = MovedItemsCount;

                if (del > 0) parts.Add($"{del} deleted file(s) safely staged");
                if (ovr > 0) parts.Add($"{ovr} updated file(s) backed up");
                if (crt > 0) parts.Add($"{crt} newly copied file(s)");
                if (mov > 0) parts.Add($"{mov} renamed/moved item(s)");

                return parts.Count > 0
                    ? string.Join("  •  ", parts)
                    : "No filesystem changes were made before abort.";
            }
        }

        /// <summary>
        /// Moves an existing file on <paramref name="peerRoot"/> into the hidden per-run staging directory
        /// so it can be restored instantaneously if the sync is aborted.
        /// </summary>
        public string StageFile(string peerRoot, string relativePath, string originalFullPath, bool isOverwrite)
        {
            string undoRoot = Path.Combine(peerRoot, UndoFolderName);
            string runDir = Path.Combine(undoRoot, RunId);
            string bucket = isOverwrite ? "overwritten" : "deleted";
            string stagedPath = Path.GetFullPath(Path.Combine(runDir, bucket, relativePath));

            Directory.CreateDirectory(undoRoot);
            try
            {
                var rootAttrs = File.GetAttributes(undoRoot);
                if ((rootAttrs & FileAttributes.Hidden) == 0)
                {
                    File.SetAttributes(undoRoot, rootAttrs | FileAttributes.Hidden);
                }
            }
            catch { }

            string? stagedParent = Path.GetDirectoryName(stagedPath);
            if (!string.IsNullOrEmpty(stagedParent))
            {
                Directory.CreateDirectory(stagedParent);
            }

            if (File.Exists(originalFullPath))
            {
                var attrs = File.GetAttributes(originalFullPath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(originalFullPath, attrs & ~FileAttributes.ReadOnly);
                }
                File.Move(originalFullPath, stagedPath, overwrite: true);
            }

            lock (_lock)
            {
                _stagingRunDirs.Add(runDir);
                _entries.Add(new SyncUndoEntry(
                    isOverwrite ? SyncUndoKind.OverwrittenFile : SyncUndoKind.DeletedFile,
                    originalFullPath,
                    stagedPath));
            }

            return stagedPath;
        }

        public void RecordCreatedFile(string createdPath)
        {
            lock (_lock) _entries.Add(new SyncUndoEntry(SyncUndoKind.CreatedFile, createdPath));
        }

        public void RecordMovedFile(string oldPath, string newPath)
        {
            lock (_lock) _entries.Add(new SyncUndoEntry(SyncUndoKind.MovedFile, oldPath, newPath));
        }

        public void RecordMovedDirectory(string oldPath, string newPath)
        {
            lock (_lock) _entries.Add(new SyncUndoEntry(SyncUndoKind.MovedDirectory, oldPath, newPath));
        }

        public void RecordCreatedDirectory(string dirPath)
        {
            lock (_lock) _entries.Add(new SyncUndoEntry(SyncUndoKind.CreatedDirectory, dirPath));
        }

        public void RecordDeletedDirectory(string dirPath)
        {
            lock (_lock) _entries.Add(new SyncUndoEntry(SyncUndoKind.DeletedDirectory, dirPath));
        }

        /// <summary>
        /// Reverts every recorded operation in reverse order, restoring all deleted &amp; overwritten files
        /// from staging, removing newly created copies, and moving renamed files/folders back.
        /// </summary>
        public (int RevertedCount, int ErrorCount) UndoAll()
        {
            List<SyncUndoEntry> snapshot;
            lock (_lock)
            {
                snapshot = _entries.ToList();
                snapshot.Reverse();
            }

            int reverted = 0;
            int errors = 0;

            foreach (var entry in snapshot)
            {
                try
                {
                    switch (entry.Kind)
                    {
                        case SyncUndoKind.DeletedFile:
                        case SyncUndoKind.OverwrittenFile:
                        {
                            if (File.Exists(entry.SecondaryPath))
                            {
                                string? parent = Path.GetDirectoryName(entry.PrimaryPath);
                                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                                if (File.Exists(entry.PrimaryPath))
                                {
                                    var attrs = File.GetAttributes(entry.PrimaryPath);
                                    if ((attrs & FileAttributes.ReadOnly) != 0)
                                        File.SetAttributes(entry.PrimaryPath, attrs & ~FileAttributes.ReadOnly);
                                }
                                File.Move(entry.SecondaryPath, entry.PrimaryPath, overwrite: true);
                                reverted++;
                            }
                            break;
                        }

                        case SyncUndoKind.CreatedFile:
                        {
                            if (File.Exists(entry.PrimaryPath))
                            {
                                var attrs = File.GetAttributes(entry.PrimaryPath);
                                if ((attrs & FileAttributes.ReadOnly) != 0)
                                    File.SetAttributes(entry.PrimaryPath, attrs & ~FileAttributes.ReadOnly);
                                File.Delete(entry.PrimaryPath);
                                reverted++;
                            }
                            break;
                        }

                        case SyncUndoKind.MovedFile:
                        {
                            if (File.Exists(entry.SecondaryPath))
                            {
                                string? parent = Path.GetDirectoryName(entry.PrimaryPath);
                                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                                File.Move(entry.SecondaryPath, entry.PrimaryPath, overwrite: true);
                                reverted++;
                            }
                            break;
                        }

                        case SyncUndoKind.MovedDirectory:
                        {
                            if (Directory.Exists(entry.SecondaryPath) && !Directory.Exists(entry.PrimaryPath))
                            {
                                string? parent = Path.GetDirectoryName(entry.PrimaryPath);
                                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                                Directory.Move(entry.SecondaryPath, entry.PrimaryPath);
                                reverted++;
                            }
                            break;
                        }

                        case SyncUndoKind.CreatedDirectory:
                        {
                            if (Directory.Exists(entry.PrimaryPath) && !Directory.EnumerateFileSystemEntries(entry.PrimaryPath).Any())
                            {
                                Directory.Delete(entry.PrimaryPath, recursive: false);
                                reverted++;
                            }
                            break;
                        }

                        case SyncUndoKind.DeletedDirectory:
                        {
                            if (!Directory.Exists(entry.PrimaryPath))
                            {
                                Directory.CreateDirectory(entry.PrimaryPath);
                                reverted++;
                            }
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SyncUndo] Failed to revert {entry.Kind} '{entry.PrimaryPath}': {ex.Message}");
                    errors++;
                }
            }

            CleanupStaging();
            lock (_lock) _entries.Clear();
            return (reverted, errors);
        }

        /// <summary>
        /// Permanently removes all per-run staging folders for this sync (called on clean completion or when user keeps partial changes).
        /// </summary>
        public void CleanupStaging()
        {
            List<string> dirs;
            lock (_lock)
            {
                dirs = _stagingRunDirs.ToList();
                _stagingRunDirs.Clear();
            }

            foreach (var runDir in dirs)
            {
                try
                {
                    if (Directory.Exists(runDir))
                    {
                        Directory.Delete(runDir, recursive: true);
                    }

                    string? undoRoot = Path.GetDirectoryName(runDir);
                    if (!string.IsNullOrEmpty(undoRoot) &&
                        Directory.Exists(undoRoot) &&
                        !Directory.EnumerateFileSystemEntries(undoRoot).Any())
                    {
                        Directory.Delete(undoRoot, recursive: false);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SyncUndo] Cleanup warning for '{runDir}': {ex.Message}");
                }
            }
        }
    }
}
