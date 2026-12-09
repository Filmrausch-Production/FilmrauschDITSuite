namespace FilmrauschDITSuite.Core.Models
{
    public enum SyncJobStatus
    {
        Queued,
        Running,
        Paused,
        Hardware_Wait,
        Completed,
        Failed,
        Cancelled
    }

    public class SyncJob
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
        public string SideA { get; set; } = string.Empty;
        public string SideB { get; set; } = string.Empty;
        public string SideAVolumeSerial { get; set; } = string.Empty;
        public string SideBVolumeSerial { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string ShootDay { get; set; } = string.Empty;

        // Settings for this specific job
        public string ProxyMode { get; set; } = "Standard (Sync Everything)";
        public string VerificationMode { get; set; } = "xxHash64 (Ultra-Fast Camera Standard)";
        public string Ignore { get; set; } = string.Empty;
        public int HashRetries { get; set; } = 3;
        public bool IsAdHoc { get; set; }

        public SyncJobStatus Status { get; set; } = SyncJobStatus.Queued;
    }
}