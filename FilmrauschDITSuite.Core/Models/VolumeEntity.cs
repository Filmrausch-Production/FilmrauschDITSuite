using System;
using System.Text.Json.Serialization; // Required for [JsonIgnore]

namespace FilmrauschDITSuite.Core.Models
{
    public class VolumeEntity
    {
        // Saved to PingPong_Volumes.json
        public string Serial { get; set; } = "UNKNOWN";
        public string LastKnownLetter { get; set; } = string.Empty;
        public string HardwareName { get; set; } = "Local Disk";
        public string CustomLabel { get; set; } = string.Empty;
        public bool IsHidden { get; set; }
        public DateTime FirstSeen { get; set; }

        // --- PROPERTIES IGNORED BY JSON SERIALIZER ---

        [JsonIgnore]
        public string HybridKey => $"{Serial}_{LastKnownLetter}";

        [JsonIgnore]
        public double TotalSpaceGB { get; set; }

        [JsonIgnore]
        public double FreeSpaceGB { get; set; }

        [JsonIgnore]
        public double UsedPercentage { get; set; }

        [JsonIgnore]
        public string StorageText => TotalSpaceGB > 0
            ? $"{FreeSpaceGB:F1} GB free of {TotalSpaceGB:F1} GB"
            : "Storage info unavailable";
    }
}