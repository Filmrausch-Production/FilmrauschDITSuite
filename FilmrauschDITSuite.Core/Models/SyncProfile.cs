using System;
using System.Collections.Generic;

namespace FilmrauschDITSuite.Core.Models
{
    public class SyncProfile
    {
        // The unique identifier for this specific sync relationship
        public string SyncID { get; set; } = Guid.NewGuid().ToString();

        public string Name { get; set; } = "New Sync Profile";

        // The Root Source Directory
        public string SourceFolder { get; set; } = string.Empty;

        // Supports two or more destination paths!
        public List<string> DestinationFolders { get; set; } = new();

        // Values from your original JSON architecture
        public string Ignore { get; set; } = string.Empty;
        public string ProxyMode { get; set; } = "Standard (Sync Everything)";
        public string VerificationMode { get; set; } = "xxHash64 (Ultra-Fast Camera Standard)";
        public int HashRetries { get; set; } = 3;
    }
}