using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FilmrauschDITSuite.Core.Models
{
    public enum MultiSyncActionKind
    {
        CreateDirectory,
        MoveDirectory,
        MoveLocal,
        CopyNew,
        UpdateExisting,
        DeleteFile,
        DeleteDirectory
    }

    public class MultiSyncActionItem
    {
        public MultiSyncActionKind Kind { get; init; }
        public string RelativePath { get; init; } = string.Empty;
        public string OldRelativePath { get; init; } = string.Empty;
        public string SourcePeerPath { get; init; } = string.Empty;
        public string TargetPeerPath { get; init; } = string.Empty;
        public long FileSize { get; init; }
        public string Reason { get; init; } = string.Empty;
        public bool IsConflict { get; init; }

        public string ActionBadge => IsConflict
            ? "⚠ CONFLICT"
            : Kind switch
            {
                MultiSyncActionKind.CopyNew => "+ COPY",
                MultiSyncActionKind.UpdateExisting => "↻ UPDATE",
                MultiSyncActionKind.MoveDirectory => "⇄ MOVE DIR",
                MultiSyncActionKind.MoveLocal => "⇄ MOVE",
                MultiSyncActionKind.DeleteFile => "✕ DELETE",
                MultiSyncActionKind.DeleteDirectory => "✕ DEL DIR",
                MultiSyncActionKind.CreateDirectory => "+ MKDIR",
                _ => "SYNC"
            };

        public string ActionColor => IsConflict
            ? "#F5B14C"
            : Kind switch
            {
                MultiSyncActionKind.DeleteFile or MultiSyncActionKind.DeleteDirectory => "#FF8A8A",
                MultiSyncActionKind.MoveLocal or MultiSyncActionKind.MoveDirectory => "#E3C98F",
                MultiSyncActionKind.UpdateExisting => "#7CC0FF",
                _ => "#34D399"
            };

        public string RouteSummary => Kind switch
        {
            MultiSyncActionKind.CopyNew or MultiSyncActionKind.UpdateExisting
                => $"{ShortPeer(SourcePeerPath)} ➔ {ShortPeer(TargetPeerPath)}",
            MultiSyncActionKind.MoveLocal or MultiSyncActionKind.MoveDirectory
                => $"{ShortPeer(TargetPeerPath)} ({OldRelativePath} ➔ {RelativePath})",
            _ => ShortPeer(TargetPeerPath)
        };

        public string SizeText => Kind is MultiSyncActionKind.CreateDirectory or MultiSyncActionKind.DeleteDirectory or MultiSyncActionKind.MoveDirectory
            ? "Folder"
            : FormatBytes(FileSize);

        private static string ShortPeer(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            string? root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(leaf) ? trimmed : $"{root}{leaf}";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1073741824L) return $"{bytes / 1073741824.0:F2} GB";
            if (bytes >= 1048576L) return $"{bytes / 1048576.0:F1} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }
    }

    public class MultiSyncPlan
    {
        public string ProfileId { get; init; } = string.Empty;
        public string ProfileName { get; init; } = string.Empty;
        public List<string> OnlinePeers { get; init; } = new();
        public List<string> OfflinePeers { get; init; } = new();
        public List<MultiSyncActionItem> Actions { get; init; } = new();
        public string? ErrorMessage { get; init; }

        public int CopyCount => Actions.Count(a => a.Kind == MultiSyncActionKind.CopyNew);
        public int UpdateCount => Actions.Count(a => a.Kind == MultiSyncActionKind.UpdateExisting);
        public int ConflictCount => Actions.Count(a => a.IsConflict);
        public int MoveCount => Actions.Count(a => a.Kind is MultiSyncActionKind.MoveLocal or MultiSyncActionKind.MoveDirectory);
        public int DeleteCount => Actions.Count(a => a.Kind is MultiSyncActionKind.DeleteFile or MultiSyncActionKind.DeleteDirectory);
        public long TotalTransferBytes => Actions
            .Where(a => a.Kind is MultiSyncActionKind.CopyNew or MultiSyncActionKind.UpdateExisting)
            .Sum(a => a.FileSize);

        public bool CanExecute => string.IsNullOrEmpty(ErrorMessage) && OnlinePeers.Count >= 2 && Actions.Count > 0;

        public List<MultiSyncActionItem> DisplayActions => Actions
            .Where(a => a.Kind != MultiSyncActionKind.CreateDirectory)
            .ToList();

        public int UnchangedCount { get; init; }

        /// <summary>
        /// Board 24: Returns actions sorted with Deletions ALWAYS first, then Moves, Updates, and Copies.
        /// </summary>
        public List<MultiSyncActionItem> GetActionsSortedDeletionsFirst(bool deletionsOnly = false)
        {
            static int Priority(MultiSyncActionKind kind) => kind switch
            {
                MultiSyncActionKind.DeleteFile => 0,
                MultiSyncActionKind.DeleteDirectory => 1,
                MultiSyncActionKind.MoveLocal => 2,
                MultiSyncActionKind.MoveDirectory => 3,
                MultiSyncActionKind.UpdateExisting => 4,
                MultiSyncActionKind.CopyNew => 5,
                _ => 6
            };

            var query = DisplayActions.AsEnumerable();
            if (deletionsOnly)
            {
                query = query.Where(a => a.Kind is MultiSyncActionKind.DeleteFile or MultiSyncActionKind.DeleteDirectory);
            }
            return query.OrderBy(a => Priority(a.Kind)).ThenBy(a => a.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Decision A4: Splits out all non-deletion operations (copies, updates, moves, creates) so Watchdog
        /// can run them immediately without wasting time, while pausing before any deletions.
        /// </summary>
        public MultiSyncPlan CreateSafeOnlyPlan()
        {
            return new MultiSyncPlan
            {
                ProfileId = ProfileId,
                ProfileName = ProfileName,
                OnlinePeers = new List<string>(OnlinePeers),
                OfflinePeers = new List<string>(OfflinePeers),
                UnchangedCount = UnchangedCount,
                Actions = Actions
                    .Where(a => a.Kind is not MultiSyncActionKind.DeleteFile and not MultiSyncActionKind.DeleteDirectory)
                    .ToList()
            };
        }

        /// <summary>
        /// Decision A4: Splits out only the planned deletions for explicit user review in Board 24 Sync Preflight.
        /// </summary>
        public MultiSyncPlan CreateDeletionsOnlyPlan()
        {
            return new MultiSyncPlan
            {
                ProfileId = ProfileId,
                ProfileName = ProfileName,
                OnlinePeers = new List<string>(OnlinePeers),
                OfflinePeers = new List<string>(OfflinePeers),
                UnchangedCount = UnchangedCount,
                Actions = Actions
                    .Where(a => a.Kind is MultiSyncActionKind.DeleteFile or MultiSyncActionKind.DeleteDirectory)
                    .ToList()
            };
        }

        /// <summary>
        /// Board 24: Exports the sync preflight plan as a formula-safe CSV string.
        /// </summary>
        public string ExportToCsv()
        {
            static string CsvSafe(string? raw)
            {
                string s = raw ?? string.Empty;
                if (s.Length > 0 && (s[0] == '=' || s[0] == '+' || s[0] == '-' || s[0] == '@'))
                    s = "'" + s;
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Action,RelativePath,SourcePeer,TargetPeer,SizeBytes,Reason");
            foreach (var a in GetActionsSortedDeletionsFirst())
            {
                sb.Append(CsvSafe(a.ActionBadge)).Append(',')
                  .Append(CsvSafe(a.RelativePath)).Append(',')
                  .Append(CsvSafe(a.SourcePeerPath)).Append(',')
                  .Append(CsvSafe(a.TargetPeerPath)).Append(',')
                  .Append(a.FileSize).Append(',')
                  .AppendLine(CsvSafe(string.IsNullOrWhiteSpace(a.Reason) ? a.RouteSummary : a.Reason));
            }
            return sb.ToString();
        }

        public string SummaryHeadline
        {
            get
            {
                if (!string.IsNullOrEmpty(ErrorMessage)) return ErrorMessage;
                if (Actions.Count == 0) return $"All {OnlinePeers.Count} online folders are 100% identical and in sync.";

                double gb = TotalTransferBytes / 1073741824.0;
                string sizeStr = TotalTransferBytes >= 1073741824L
                    ? $"{gb:F2} GB"
                    : $"{TotalTransferBytes / 1048576.0:F1} MB";

                string conflictSuffix = ConflictCount > 0 ? $" • ⚠ {ConflictCount} dual-edit conflict(s)" : string.Empty;
                return $"+{CopyCount} new • ↻ {UpdateCount} updated ({sizeStr}) • ⇄ {MoveCount} moves • ✕ {DeleteCount} deletions{conflictSuffix} across {OnlinePeers.Count} online folders";
            }
        }
    }

    public class PeerFolderStatus
    {
        public string Path { get; init; } = string.Empty;
        public bool IsOnline { get; init; }
        public string StatusDot => IsOnline ? "●" : "○";
        public string Label => IsOnline ? Path : $"{Path} (Offline)";
    }
}
