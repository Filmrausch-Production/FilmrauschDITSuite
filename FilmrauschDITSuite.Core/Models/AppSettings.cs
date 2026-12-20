using FilmrauschDITSuite.Core.Theming;

namespace FilmrauschDITSuite.Core.Models
{
    public enum ExcludeRuleMode
    {
        InheritAndAdd,
        Override
    }

    public enum PartialFileCleanupPolicy
    {
        RemoveAndList,
        KeepFlaggedIncomplete
    }

    public class AppSettings
    {
        // Active Production Context (persisted last-opened project + global operator default)
        public string ActiveProjectId { get; set; } = string.Empty;
        public string ActiveProjectName { get; set; } = "Untitled Production";
        public string ActiveShootDay { get; set; } = "Day 01";
        public string OperatorName { get; set; } = string.Empty;

        // Global Watchdog Behavior when switching between projects (default: keep active in background)
        public bool KeepProjectWatchdogsActiveOnSwitch { get; set; } = true;
        public bool RequireSyncConfirmation { get; set; } = false;

        // Global Scanner & Verification Defaults
        public string GlobalIgnores { get; set; } = "CacheClip, Media Cache, *.tmp, *.pkf, .DS_Store, Thumbs.db, TRASH";
        public string HeavyExts { get; set; } = ".braw, .r3d, .mxf, .ari, .cri, .crm, .arx, .nev";
        public string BitrateThreshold { get; set; } = "12";
        public bool CloseMinimizes { get; set; } = true;
        public bool RunOnWindowsStartup { get; set; } = false;
        public string DefaultHashAlgo { get; set; } = "xxHash64 (Ultra-Fast Camera Standard)";
        public string HashRetries { get; set; } = "3";
        public PartialFileCleanupPolicy PartialFileOnCancel { get; set; } = PartialFileCleanupPolicy.RemoveAndList;
        public bool EnableAudioChimes { get; set; } = true;
        public double CloudBandwidthLimitMBps { get; set; } = 0; // 0 = Unlimited
        public string GoogleOAuthClientId { get; set; } = string.Empty;
        public string GoogleOAuthClientSecret { get; set; } = string.Empty;

        // v1.2 UI/UX Redesign: Appearance & Automatic Theme Schedule
        public ThemeSettings Theme { get; set; } = new();
    }
}
