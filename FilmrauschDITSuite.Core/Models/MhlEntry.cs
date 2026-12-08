using System;

namespace FilmrauschDITSuite.Core.Models
{
    public class MhlEntry
    {
        public string RelativePath { get; set; } = string.Empty;
        public long Size { get; set; }
        public string HashString { get; set; } = string.Empty;
        public string HashAlgorithm { get; set; } = "sha1";
        public string LastModifiedUtc { get; set; } = string.Empty;
        public string CreationDateUtc { get; set; } = string.Empty;
    }
}