using System;

namespace FilmrauschDITSuite.Core.Models
{
    public class FileStateEntity
    {
        public string Type { get; set; } = "File";
        public DateTime LastModified { get; set; }
        public long Size { get; set; }
        public string Fingerprint { get; set; } = string.Empty;
        public string Classification { get; set; } = "Standard";
        public double? CachedBitrateMbps { get; set; }
    }
}