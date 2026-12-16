using System;
using System.Reflection;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace FilmrauschDITSuite.UI.Services
{
    public sealed record UpdateCheckResult(
        bool Success,
        bool UpdateReady,
        string? TargetVersion,
        string StatusMessage);

    /// <summary>
    /// Safe Velopack Auto-Updater connected to the public releases-only GitHub repository
    /// (Filmrausch-Production/FilmrauschDITSuite-Releases).
    /// Enforces a hard DIT Safety Lock so updates NEVER restart while any transfer is active or queued.
    /// </summary>
    public sealed class UpdateService
    {
        public const string ReleasesRepoUrl = "https://github.com/Filmrausch-Production/FilmrauschDITSuite-Releases";

        private readonly UpdateManager _manager;
        private UpdateInfo? _pendingUpdate;

        public UpdateService()
        {
            var source = new GithubSource(ReleasesRepoUrl, accessToken: null, prerelease: false);
            _manager = new UpdateManager(source);
        }

        public bool IsInstalledViaVelopack => _manager.IsInstalled;

        public string CurrentVersionDisplay
        {
            get
            {
                try
                {
                    if (_manager.IsInstalled && _manager.CurrentVersion != null)
                    {
                        return $"v{_manager.CurrentVersion}";
                    }
                }
                catch { }

                var v = Assembly.GetExecutingAssembly().GetName().Version;
                return v != null ? $"v{v.Major}.{v.Minor}.{v.Build}" : "v1.0.0";
            }
        }

        public string? PendingVersion => _pendingUpdate?.TargetFullRelease?.Version?.ToString();

        public async Task<UpdateCheckResult> CheckAndDownloadAsync(Action<int>? onProgress = null)
        {
            if (!_manager.IsInstalled)
            {
                return new UpdateCheckResult(
                    Success: true,
                    UpdateReady: false,
                    TargetVersion: null,
                    StatusMessage: $"Running portable/dev build ({CurrentVersionDisplay}) — install via Setup.exe to enable automatic delta updates.");
            }

            try
            {
                var info = await _manager.CheckForUpdatesAsync();
                if (info == null)
                {
                    return new UpdateCheckResult(
                        Success: true,
                        UpdateReady: false,
                        TargetVersion: null,
                        StatusMessage: $"Filmrausch DIT Suite {CurrentVersionDisplay} is up to date.");
                }

                string targetVer = info.TargetFullRelease.Version.ToString();
                await _manager.DownloadUpdatesAsync(info, progress => onProgress?.Invoke(progress));
                _pendingUpdate = info;

                return new UpdateCheckResult(
                    Success: true,
                    UpdateReady: true,
                    TargetVersion: targetVer,
                    StatusMessage: $"Update v{targetVer} downloaded and ready to install.");
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult(
                    Success: false,
                    UpdateReady: false,
                    TargetVersion: null,
                    StatusMessage: $"Update check skipped (offline or unavailable): {ex.Message}");
            }
        }

        /// <summary>
        /// Applies the downloaded update and restarts the application.
        /// Strictly blocked if any transfer, offload, sync, or cloud upload is running or queued!
        /// </summary>
        public bool TryApplyUpdatesAndRestart(bool hasActiveOrQueuedWork, out string message)
        {
            if (hasActiveOrQueuedWork)
            {
                message = "DIT Safety Lock: Cannot restart for update while a transfer, sync, or cloud upload is active or queued.";
                return false;
            }

            if (_pendingUpdate == null)
            {
                message = "No downloaded update is pending.";
                return false;
            }

            try
            {
                message = $"Installing update v{PendingVersion} and restarting...";
                _manager.ApplyUpdatesAndRestart(_pendingUpdate);
                return true;
            }
            catch (Exception ex)
            {
                message = $"Failed to apply update: {ex.Message}";
                return false;
            }
        }
    }
}
