namespace FilmrauschDITSuite.Core.Models
{
    public class AppSettings
    {
        public string GlobalIgnores { get; set; } = "CacheClip, Media Cache, *.tmp, *.pkf, .DS_Store, Thumbs.db, TRASH";
        public string HeavyExts { get; set; } = ".braw, .r3d, .mxf, .ari, .cri, .crm, .arx, .nev";
        public string BitrateThreshold { get; set; } = "12";
        public bool CloseMinimizes { get; set; } = false;
        public string DefaultHashAlgo { get; set; } = "xxHash64 (Ultra-Fast Camera Standard)";
        public string HashRetries { get; set; } = "3";
    }
}