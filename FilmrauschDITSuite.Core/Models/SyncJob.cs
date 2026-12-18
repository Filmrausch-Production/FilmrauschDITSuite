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
        public string ProjectId { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string ShootDay { get; set; } = string.Empty;

        // N-Way Multi-Folder Sync Payload (when running a multi-peer SyncProfile)
        [System.Text.Json.Serialization.JsonIgnore]
        public SyncProfile? MultiPeerProfile { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public MultiSyncPlan? PrecomputedPlan { get; set; }

        // 1 -> N Simultaneous Camera Card Offload Payload
        [System.Text.Json.Serialization.JsonIgnore]
        public OffloadRequest? OffloadRequest { get; set; }

        // Settings for this specific job
        public string ProxyMode { get; set; } = "Standard (Sync Everything)";
        public string VerificationMode { get; set; } = "xxHash64 (Ultra-Fast Camera Standard)";
        public string Ignore { get; set; } = string.Empty;
        public int HashRetries { get; set; } = 3;
        public bool IsAdHoc { get; set; }
        public int FollowUpPassNumber { get; set; } = 0;

        public SyncJobStatus Status { get; set; } = SyncJobStatus.Queued;

        [System.Text.Json.Serialization.JsonIgnore]
        public string OriginTypeBadge => OffloadRequest != null ? "OFFLOAD" : "SYNC";

        [System.Text.Json.Serialization.JsonIgnore]
        public string OriginDisplay
        {
            get
            {
                string proj = !string.IsNullOrWhiteSpace(ProjectName) ? ProjectName.Trim() : "GLOBAL";
                string jobLabel = OffloadRequest != null
                    ? OffloadRequest.EffectiveJobName
                    : (MultiPeerProfile != null && !string.IsNullOrWhiteSpace(MultiPeerProfile.Name)
                        ? MultiPeerProfile.Name
                        : Name);
                return $"{proj}  •  {OriginTypeBadge}: {jobLabel}";
            }
        }
    }
}