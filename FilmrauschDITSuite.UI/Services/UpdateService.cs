using System;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace FilmrauschDITSuite.UI.Services
{
    public sealed record UpdateCheckResult(
        bool Success,
        bool UpdateAvailable,
        bool UpdateDownloaded,
        string? TargetVersion,
        string ReleaseDateDisplay,
        string ChangelogText,
        string ReleaseUrl,
        string StatusMessage);

    /// <summary>
    /// Safe Velopack Auto-Updater connected to the public releases-only GitHub repository
    /// (Filmrausch-Production/FilmrauschDITSuite-Releases).
    /// Checks for updates and fetches GitHub Release notes BEFORE downloading or installing,
    /// and enforces a hard DIT Safety Lock so updates NEVER restart while any transfer is active or queued.
    /// </summary>
    public sealed class UpdateService
    {
        public const string ReleasesRepoUrl = "https://github.com/Filmrausch-Production/FilmrauschDITSuite-Releases";
        private const string ReleasesApiBase = "https://api.github.com/repos/Filmrausch-Production/FilmrauschDITSuite-Releases/releases";

        private static readonly HttpClient Http = CreateHttpClient();

        private readonly UpdateManager _manager;
        private UpdateInfo? _availableUpdate;
        private UpdateInfo? _downloadedUpdate;

        public UpdateService()
        {
            var source = new GithubSource(ReleasesRepoUrl, accessToken: null, prerelease: false);
            _manager = new UpdateManager(source);
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FilmrauschDITSuite-Updater/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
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

                var infoVer = Assembly.GetExecutingAssembly()
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(infoVer) && infoVer.StartsWith("preview-", StringComparison.OrdinalIgnoreCase))
                {
                    int plusIdx = infoVer.IndexOf('+');
                    string clean = plusIdx > 0 ? infoVer.Substring(0, plusIdx) : infoVer;
                    // Keep short form e.g. "preview-65531a0"
                    var parts = clean.Split('-');
                    return parts.Length >= 2 ? $"{parts[0]}-{parts[1]}" : clean;
                }

                var v = Assembly.GetExecutingAssembly().GetName().Version;
                return v != null ? $"v{v.Major}.{v.Minor}.{v.Build}" : "v1.0.0";
            }
        }

        public string? AvailableVersion => _availableUpdate?.TargetFullRelease?.Version?.ToString();
        public string? DownloadedVersion => _downloadedUpdate?.TargetFullRelease?.Version?.ToString();
        public bool HasDownloadedUpdate => _downloadedUpdate != null;

        /// <summary>
        /// Checks GitHub Releases for a newer version and fetches its changelog WITHOUT downloading the installer yet.
        /// Users can review every change before deciding to download or install.
        /// </summary>
        public async Task<UpdateCheckResult> CheckForUpdatesOnlyAsync()
        {
            if (!_manager.IsInstalled)
            {
                var (latestTag, dateDisp, notes, url) = await FetchReleaseNotesAsync(null);
                string? cleanLatest = latestTag?.TrimStart('v', 'V');
                bool newerPublicRelease = IsRemoteVersionNewer(cleanLatest, CurrentVersionDisplay);

                string status = string.IsNullOrWhiteSpace(latestTag)
                    ? $"Running portable/preview build ({CurrentVersionDisplay}) — install via Setup.exe to enable automatic delta updates."
                    : (newerPublicRelease
                        ? $"New release {latestTag} is available (currently running {CurrentVersionDisplay})."
                        : $"Running preview/portable build ({CurrentVersionDisplay}). Latest public release: {latestTag}.");

                return new UpdateCheckResult(
                    Success: true,
                    UpdateAvailable: newerPublicRelease,
                    UpdateDownloaded: false,
                    TargetVersion: cleanLatest,
                    ReleaseDateDisplay: dateDisp,
                    ChangelogText: notes,
                    ReleaseUrl: url,
                    StatusMessage: status);
            }

            try
            {
                var info = await _manager.CheckForUpdatesAsync();
                if (info == null)
                {
                    _availableUpdate = null;
                    var (_, dateDisp, notes, url) = await FetchReleaseNotesAsync(CurrentVersionDisplay.TrimStart('v'));
                    return new UpdateCheckResult(
                        Success: true,
                        UpdateAvailable: false,
                        UpdateDownloaded: false,
                        TargetVersion: null,
                        ReleaseDateDisplay: dateDisp,
                        ChangelogText: notes,
                        ReleaseUrl: url,
                        StatusMessage: $"Filmrausch DIT Suite {CurrentVersionDisplay} is up to date.");
                }

                _availableUpdate = info;
                string targetVer = info.TargetFullRelease.Version.ToString();
                bool alreadyDownloaded = _downloadedUpdate != null &&
                                         string.Equals(DownloadedVersion, targetVer, StringComparison.OrdinalIgnoreCase);

                var (_, relDate, relNotes, relUrl) = await FetchReleaseNotesAsync(targetVer);

                return new UpdateCheckResult(
                    Success: true,
                    UpdateAvailable: true,
                    UpdateDownloaded: alreadyDownloaded,
                    TargetVersion: targetVer,
                    ReleaseDateDisplay: relDate,
                    ChangelogText: relNotes,
                    ReleaseUrl: relUrl,
                    StatusMessage: alreadyDownloaded
                        ? $"Update v{targetVer} downloaded and ready to install."
                        : $"Update v{targetVer} is available — review the changelog before downloading.");
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult(
                    Success: false,
                    UpdateAvailable: false,
                    UpdateDownloaded: false,
                    TargetVersion: null,
                    ReleaseDateDisplay: string.Empty,
                    ChangelogText: string.Empty,
                    ReleaseUrl: $"{ReleasesRepoUrl}/releases",
                    StatusMessage: $"Update check skipped (offline or unavailable): {ex.Message}");
            }
        }

        /// <summary>
        /// Downloads the previously checked update with progress reporting (0–100).
        /// </summary>
        public async Task<UpdateCheckResult> DownloadPendingUpdateAsync(Action<int>? onProgress = null)
        {
            if (!_manager.IsInstalled || _availableUpdate == null)
            {
                return new UpdateCheckResult(
                    Success: false,
                    UpdateAvailable: false,
                    UpdateDownloaded: false,
                    TargetVersion: null,
                    ReleaseDateDisplay: string.Empty,
                    ChangelogText: string.Empty,
                    ReleaseUrl: $"{ReleasesRepoUrl}/releases",
                    StatusMessage: "No update is pending download. Check for updates first.");
            }

            try
            {
                string targetVer = _availableUpdate.TargetFullRelease.Version.ToString();
                await _manager.DownloadUpdatesAsync(_availableUpdate, progress => onProgress?.Invoke(progress));
                _downloadedUpdate = _availableUpdate;

                return new UpdateCheckResult(
                    Success: true,
                    UpdateAvailable: true,
                    UpdateDownloaded: true,
                    TargetVersion: targetVer,
                    ReleaseDateDisplay: string.Empty,
                    ChangelogText: string.Empty,
                    ReleaseUrl: $"{ReleasesRepoUrl}/releases/tag/v{targetVer}",
                    StatusMessage: $"Update v{targetVer} downloaded and ready to install.");
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult(
                    Success: false,
                    UpdateAvailable: true,
                    UpdateDownloaded: false,
                    TargetVersion: AvailableVersion,
                    ReleaseDateDisplay: string.Empty,
                    ChangelogText: string.Empty,
                    ReleaseUrl: $"{ReleasesRepoUrl}/releases",
                    StatusMessage: $"Download failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Applies the downloaded update and restarts the application.
        /// Strictly blocked if any transfer, offload, sync, cloud upload, or proxy transcode is running or queued!
        /// </summary>
        public bool TryApplyUpdatesAndRestart(bool hasActiveOrQueuedWork, out string message)
        {
            if (hasActiveOrQueuedWork)
            {
                message = "DIT Safety Lock: Cannot restart for update while a transfer, sync, cloud upload, or proxy transcode is active or queued.";
                return false;
            }

            if (_downloadedUpdate == null)
            {
                message = "Please download the update before installing.";
                return false;
            }

            try
            {
                message = $"Installing update v{DownloadedVersion} and restarting...";
                _manager.ApplyUpdatesAndRestart(_downloadedUpdate);
                return true;
            }
            catch (Exception ex)
            {
                message = $"Failed to apply update: {ex.Message}";
                return false;
            }
        }

        private static bool IsRemoteVersionNewer(string? remoteVerStr, string currentVerDisplay)
        {
            if (string.IsNullOrWhiteSpace(remoteVerStr)) return false;
            string curClean = (currentVerDisplay ?? string.Empty).TrimStart('v', 'V').Split('-', '+')[0];
            string remClean = remoteVerStr.TrimStart('v', 'V').Split('-', '+')[0];
            if (Version.TryParse(remClean, out var remVer) && Version.TryParse(curClean, out var curVer))
            {
                return remVer > curVer;
            }
            return false;
        }

        private static async Task<(string? Tag, string DateDisplay, string Notes, string Url)> FetchReleaseNotesAsync(string? version)
        {
            string fallbackUrl = string.IsNullOrWhiteSpace(version)
                ? $"{ReleasesRepoUrl}/releases"
                : $"{ReleasesRepoUrl}/releases/tag/v{version}";

            string[] endpoints = string.IsNullOrWhiteSpace(version)
                ? new[] { $"{ReleasesApiBase}/latest" }
                : new[] { $"{ReleasesApiBase}/tags/v{version}", $"{ReleasesApiBase}/latest" };

            foreach (var endpoint in endpoints)
            {
                try
                {
                    using var resp = await Http.GetAsync(endpoint);
                    if (!resp.IsSuccessStatusCode) continue;

                    string json = await resp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    string? tag = root.TryGetProperty("tag_name", out var tEl) ? tEl.GetString() : null;
                    string? htmlUrl = root.TryGetProperty("html_url", out var uEl) ? uEl.GetString() : fallbackUrl;
                    string? body = root.TryGetProperty("body", out var bEl) ? bEl.GetString() : null;
                    string dateDisplay = string.Empty;

                    if (root.TryGetProperty("published_at", out var pEl) &&
                        DateTime.TryParse(pEl.GetString(), out var published))
                    {
                        dateDisplay = published.ToLocalTime().ToString("yyyy-MM-dd");
                    }

                    string cleanBody = string.IsNullOrWhiteSpace(body)
                        ? "No detailed release notes were published for this version yet.\nVisit the GitHub Release page for full details."
                        : body.Trim();

                    return (tag, dateDisplay, cleanBody, htmlUrl ?? fallbackUrl);
                }
                catch
                {
                    // Fall through to next endpoint or graceful fallback
                }
            }

            return (
                version != null ? $"v{version}" : null,
                string.Empty,
                "Release notes could not be loaded (offline or GitHub API rate-limited).\nYou can view the changelog on GitHub before updating.",
                fallbackUrl);
        }
    }
}
