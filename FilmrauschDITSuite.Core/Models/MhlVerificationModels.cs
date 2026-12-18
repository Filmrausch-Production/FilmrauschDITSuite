using System;
using System.Collections.Generic;
using System.Linq;

namespace FilmrauschDITSuite.Core.Models
{
    public enum MhlFileVerificationStatus
    {
        VerifiedOk,
        HashMismatch,
        Missing,
        ExtraUnlisted,
        Error
    }

    public sealed class MhlFileVerificationItem
    {
        public string RelativePath { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public long ExpectedSizeBytes { get; init; }
        public long ActualSizeBytes { get; init; }
        public string Algorithm { get; init; } = string.Empty;
        public string ExpectedHash { get; init; } = string.Empty;
        public string ActualHash { get; init; } = string.Empty;
        public string ManifestFileName { get; init; } = string.Empty;
        public MhlFileVerificationStatus Status { get; init; }
        public string Detail { get; init; } = string.Empty;

        public string StatusLabel => Status switch
        {
            MhlFileVerificationStatus.VerifiedOk => "VERIFIED OK",
            MhlFileVerificationStatus.HashMismatch => "HASH MISMATCH",
            MhlFileVerificationStatus.Missing => "MISSING",
            MhlFileVerificationStatus.ExtraUnlisted => "EXTRA / UNLISTED",
            _ => "ERROR"
        };

        public string StatusColor => Status switch
        {
            MhlFileVerificationStatus.VerifiedOk => "#10B981",
            MhlFileVerificationStatus.HashMismatch => "#EF4444",
            MhlFileVerificationStatus.Missing => "#F59E0B",
            MhlFileVerificationStatus.ExtraUnlisted => "#9EC3E8",
            _ => "#EF4444"
        };

        public string SizeDisplay => TransferFileRecord.FormatBytes(ActualSizeBytes > 0 ? ActualSizeBytes : ExpectedSizeBytes);
    }

    public sealed class MhlVerificationProgress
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

    public sealed class MhlVerificationReport
    {
        public string RootFolderPath { get; init; } = string.Empty;
        public int ManifestCount { get; init; }
        public List<string> ManifestFiles { get; init; } = new();
        public DateTime StartedUtc { get; init; }
        public DateTime CompletedUtc { get; init; }
        public TimeSpan Duration => CompletedUtc - StartedUtc;
        public long TotalBytesVerified { get; init; }
        public bool WasCancelled { get; init; }
        public List<MhlFileVerificationItem> Items { get; init; } = new();

        public int VerifiedOkCount => Items.Count(i => i.Status == MhlFileVerificationStatus.VerifiedOk);
        public int HashMismatchCount => Items.Count(i => i.Status == MhlFileVerificationStatus.HashMismatch);
        public int MissingCount => Items.Count(i => i.Status == MhlFileVerificationStatus.Missing);
        public int ExtraUnlistedCount => Items.Count(i => i.Status == MhlFileVerificationStatus.ExtraUnlisted);
        public int ErrorCount => Items.Count(i => i.Status == MhlFileVerificationStatus.Error);

        public bool IsSealedClean => !WasCancelled && ManifestCount > 0 &&
                                     HashMismatchCount == 0 && MissingCount == 0 && ErrorCount == 0;

        public string VerdictTitle => WasCancelled
            ? "VERIFICATION CANCELLED"
            : ManifestCount == 0
                ? "NO ASC-MHL MANIFEST FOUND"
                : IsSealedClean
                    ? (ExtraUnlistedCount == 0
                        ? "SEAL VERIFIED — 100% CRYPTOGRAPHICALLY INTACT"
                        : $"SEAL VERIFIED ({ExtraUnlistedCount} EXTRA UNLISTED FILE(S))")
                    : $"VERIFICATION FAILED — {HashMismatchCount} CORRUPTED • {MissingCount} MISSING";

        public string VerdictColor => WasCancelled
            ? "#A1A1AA"
            : IsSealedClean
                ? (ExtraUnlistedCount == 0 ? "#10B981" : "#F59E0B")
                : "#EF4444";

        public string SummaryLine =>
            $"{VerifiedOkCount} verified • {HashMismatchCount} mismatch • {MissingCount} missing • {ExtraUnlistedCount} extra • {TransferFileRecord.FormatBytes(TotalBytesVerified)} in {Duration.TotalSeconds:F1}s";
    }
}
