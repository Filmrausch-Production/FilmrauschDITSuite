namespace FilmrauschDITSuite.Core.Models
{
    public enum SyncActionType
    {
        CopyAToB,
        CopyBToA,
        DeleteA,
        DeleteB,
        MoveA, // Local rename/move optimization
        MoveB,
        Skip
    }
    public enum FileClassification
    {
        Standard,
        Heavy, // .braw, .r3d, .mxf, etc.
        Proxy  // Files inside \Proxy\ folders
    }
    public class FileState
    {
        public string RelativePath { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public long Size { get; set; }
        public string LastModifiedUtc { get; set; } = string.Empty;
        public FileClassification Classification { get; set; } = FileClassification.Standard;
        public double? BitrateMbps { get; set; }
        public string Fingerprint => $"{Size}_{LastModifiedUtc}";
    }
    public class PendingSyncTask
    {
        public SyncActionType Action { get; set; }
        public string RelativePath { get; set; } = string.Empty;
        public string OldRelativePath { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public long Weight { get; set; } // Used for calculating progress bars
    }
}