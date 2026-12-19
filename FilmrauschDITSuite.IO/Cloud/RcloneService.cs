using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Security;
using FilmrauschDITSuite.IO.Media;

namespace FilmrauschDITSuite.IO.Cloud
{
    public sealed record ParsedCloudFolderLink(
        string DetectedProviderKind, // "drive" | "dropbox" | "onedrive" | ""
        string? GoogleDriveFolderId,
        string? RemoteSubPath);

    /// <summary>
    /// Integrates rclone under the hood for direct live uploads to Google Drive, Dropbox, and OneDrive
    /// via 1-click browser OAuth sign-in + pasting any cloud folder URL, with live progress and --bwlimit throttling.
    /// Uses an isolated config file in %LOCALAPPDATA%\FilmrauschDITSuite\rclone.conf.
    /// </summary>
    public sealed class RcloneService
    {
        private static readonly Regex ValidRemoteNameRegex = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.Compiled);
        private readonly string _dataDir;
        private string? _rclonePath;
        private Process? _activeOAuthProcess;
        private readonly object _oauthLock = new();
        public string ConfigPath { get; }

        public bool IsAvailable
        {
            get
            {
                _rclonePath ??= LocateRclone();
                return !string.IsNullOrEmpty(_rclonePath) && File.Exists(_rclonePath);
            }
        }

        public string? ExecutablePath
        {
            get
            {
                _rclonePath ??= LocateRclone();
                return _rclonePath;
            }
        }

        public RcloneService()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _dataDir = Path.Combine(localAppData, "FilmrauschDITSuite");
            Directory.CreateDirectory(_dataDir);
            ConfigPath = Path.Combine(_dataDir, "rclone.conf");
            _rclonePath = LocateRclone();
        }

        public static bool IsValidRemoteName(string? name)
            => !string.IsNullOrWhiteSpace(name) && ValidRemoteNameRegex.IsMatch(name.Trim().TrimEnd(':'));

        private ProcessStartInfo CreateRclonePsi()
        {
            var psi = new ProcessStartInfo
            {
                FileName = _rclonePath!,
                WorkingDirectory = Path.GetTempPath(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            EnsureConfigEncryptedIfPlaintext();
            string configPass = DpapiSecretProtector.GetOrCreateRcloneConfigPassphrase(_dataDir);
            psi.Environment["RCLONE_CONFIG_PASS"] = configPass;
            return psi;
        }

        /// <summary>
        /// Automatically encrypts any pre-existing plaintext rclone.conf into RCLONE_CONFIG_PASS format
        /// using rclone's built-in config encryption so OAuth refresh tokens never sit in plaintext on disk!
        /// </summary>
        public void EnsureConfigEncryptedIfPlaintext()
        {
            if (!IsAvailable || !File.Exists(ConfigPath)) return;

            try
            {
                bool alreadyEncrypted = File.ReadLines(ConfigPath).Take(10)
                    .Any(l => l.Contains("RCLONE_ENCRYPT_V0", StringComparison.Ordinal));
                if (alreadyEncrypted)
                    return; // Already encrypted!

                string configPass = DpapiSecretProtector.GetOrCreateRcloneConfigPassphrase(_dataDir);
                var psi = new ProcessStartInfo
                {
                    FileName = _rclonePath!,
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.Environment["RCLONE_CONFIG_PASS"] = configPass;
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(ConfigPath);
                psi.ArgumentList.Add("config");
                psi.ArgumentList.Add("encryption");
                psi.ArgumentList.Add("set");
                psi.ArgumentList.Add("--password-command");
                psi.ArgumentList.Add("cmd /c echo %RCLONE_CONFIG_PASS%");

                using var proc = Process.Start(psi);
                if (proc == null) return;
                ChildProcessJobTracker.Attach(proc);
                try { proc.StandardInput.Close(); } catch { }
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(3000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
                _ = outTask.Exception;
                _ = errTask.Exception;
            }
            catch { }
        }

        public void RefreshAvailability() => _rclonePath = LocateRclone();

        /// <summary>
        /// Parses a pasted Google Drive, Dropbox, or OneDrive folder URL into its provider kind + folder ID / subpath.
        /// </summary>
        public static ParsedCloudFolderLink ParseCloudFolderLink(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
                return new ParsedCloudFolderLink(string.Empty, null, null);

            string trimmed = rawUrl.Trim();

            // Google Drive: https://drive.google.com/drive/folders/1AbCdEf... or /drive/u/0/folders/1AbCdEf...?usp=sharing
            var gdriveMatch = Regex.Match(trimmed, @"drive\.google\.com/drive/(?:u/\d+/)?folders/([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
            if (gdriveMatch.Success)
            {
                return new ParsedCloudFolderLink("drive", gdriveMatch.Groups[1].Value, string.Empty);
            }

            // Google Drive alternate open?id=...
            var gdriveIdMatch = Regex.Match(trimmed, @"drive\.google\.com/open\?id=([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
            if (gdriveIdMatch.Success)
            {
                return new ParsedCloudFolderLink("drive", gdriveIdMatch.Groups[1].Value, string.Empty);
            }

            // Dropbox: https://www.dropbox.com/home/Folder/Subfolder
            var dropboxMatch = Regex.Match(trimmed, @"dropbox\.com/home/([^?#]+)", RegexOptions.IgnoreCase);
            if (dropboxMatch.Success)
            {
                string sub = Uri.UnescapeDataString(dropboxMatch.Groups[1].Value).Trim('/');
                return new ParsedCloudFolderLink("dropbox", null, sub);
            }

            // OneDrive
            if (trimmed.Contains("onedrive.live.com", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("sharepoint.com", StringComparison.OrdinalIgnoreCase))
            {
                return new ParsedCloudFolderLink("onedrive", null, string.Empty);
            }

            return new ParsedCloudFolderLink(string.Empty, null, trimmed.Trim('/', '\\'));
        }

        public async Task<List<string>> ListConnectedRemotesAsync(CancellationToken ct = default)
            => await Task.Run(ListConnectedRemotes, ct);

        public List<string> ListConnectedRemotes()
        {
            var remotes = new List<string>();
            if (!IsAvailable || !File.Exists(ConfigPath)) return remotes;

            try
            {
                var psi = CreateRclonePsi();
                psi.RedirectStandardInput = true;
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(ConfigPath);
                psi.ArgumentList.Add("listremotes");

                using var proc = Process.Start(psi);
                if (proc == null) return remotes;
                ChildProcessJobTracker.Attach(proc);
                try { proc.StandardInput.Close(); } catch { }

                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(5000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    return remotes;
                }
                _ = stderrTask.GetAwaiter().GetResult();
                string output = stdoutTask.GetAwaiter().GetResult();

                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string name = line.Trim().TrimEnd(':');
                    if (IsValidRemoteName(name)) remotes.Add(name);
                }
            }
            catch { }

            return remotes;
        }

        /// <summary>
        /// Permanently removes a saved OAuth remote account from Filmrausch's isolated rclone.conf.
        /// </summary>
        public async Task<(bool Success, string Message)> RemoveRemoteAsync(string remoteName, CancellationToken ct = default)
        {
            string cleanName = (remoteName ?? string.Empty).Trim().TrimEnd(':');
            if (!IsValidRemoteName(cleanName))
                return (false, "Invalid cloud account name.");
            if (!IsAvailable)
                return (false, "rclone is not installed.");

            try
            {
                var psi = CreateRclonePsi();
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(ConfigPath);
                psi.ArgumentList.Add("config");
                psi.ArgumentList.Add("delete");
                psi.ArgumentList.Add(cleanName);

                using var proc = Process.Start(psi);
                if (proc == null) return (false, "Failed to start rclone.");
                ChildProcessJobTracker.Attach(proc);
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
                var stderrTask = proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                _ = await stdoutTask;
                string stderr = await stderrTask;

                if (proc.ExitCode == 0)
                    return (true, $"Signed out and removed cloud account '{cleanName}'.");
                return (false, $"Could not remove account '{cleanName}': {stderr.Trim()}");
            }
            catch (Exception ex)
            {
                return (false, $"Error removing account '{cleanName}': {ex.Message}");
            }
        }

        /// <summary>
        /// Launches rclone's built-in OAuth browser login flow for Google Drive, Dropbox, or OneDrive.
        /// Opens the user's browser once and saves the auto-refreshing token in Filmrausch's rclone.conf.
        /// </summary>
        public async Task<(bool Success, string Message)> ConnectAccountInteractiveAsync(
            string remoteName,
            string providerKind,
            string? customClientId = null,
            string? customClientSecret = null,
            CancellationToken ct = default)
        {
            if (!IsAvailable)
                return (false, "rclone is not installed yet. Click 'Install rclone' first.");

            string safeRemote = new string((remoteName ?? "cloud").Trim().Where(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-').ToArray()).TrimStart('-', '_');
            if (safeRemote.Length > 64) safeRemote = safeRemote.Substring(0, 64);
            if (!IsValidRemoteName(safeRemote)) safeRemote = "filmrausch_cloud";

            string rcloneType = providerKind?.ToLowerInvariant() switch
            {
                "dropbox" => "dropbox",
                "onedrive" => "onedrive",
                _ => "drive"
            };

            // Prefer our own native C# OAuth 2.0 + PKCE Loopback flow (zero port 53682 collisions,
            // branded Filmrausch confirmation page, uses built-in Filmrausch App ID or optional override!)
            if (CloudOAuthService.HasBuiltInCredentials(rcloneType) || !string.IsNullOrWhiteSpace(customClientId))
            {
                var nativeOAuth = new CloudOAuthService();
                var nativeRes = await nativeOAuth.SignInAndSaveRemoteAsync(
                    ConfigPath,
                    safeRemote,
                    rcloneType,
                    customClientId,
                    customClientSecret,
                    saveRemoteViaRcloneAsync: SaveRemoteViaEncryptedRcloneAsync,
                    ct: ct);
                if (nativeRes.Success || nativeRes.Message != "NO_CLIENT_ID")
                {
                    return (nativeRes.Success, nativeRes.Message);
                }
            }

            // Cancel any previous Filmrausch-spawned OAuth child process (never kill unrelated user rclone processes!)
            lock (_oauthLock)
            {
                if (_activeOAuthProcess != null)
                {
                    try { if (!_activeOAuthProcess.HasExited) _activeOAuthProcess.Kill(entireProcessTree: true); } catch { }
                    _activeOAuthProcess = null;
                }
            }

            try
            {
                var psi = CreateRclonePsi();
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(ConfigPath);
                psi.ArgumentList.Add("config");
                psi.ArgumentList.Add("create");
                psi.ArgumentList.Add(safeRemote);
                psi.ArgumentList.Add(rcloneType);

                // Pass client_id / client_secret via process environment variables rather than CLI arguments
                // so credentials are never exposed in WMI / Task Manager command-line inspection!
                string envPrefix = rcloneType.ToUpperInvariant();
                if (!string.IsNullOrWhiteSpace(customClientId))
                {
                    psi.Environment[$"RCLONE_{envPrefix}_CLIENT_ID"] = customClientId.Trim();
                }
                if (!string.IsNullOrWhiteSpace(customClientSecret))
                {
                    psi.Environment[$"RCLONE_{envPrefix}_CLIENT_SECRET"] = customClientSecret.Trim();
                }
                if (rcloneType == "drive")
                {
                    psi.ArgumentList.Add("scope=drive");
                }

                using var proc = Process.Start(psi);
                if (proc == null) return (false, "Failed to launch rclone OAuth login.");
                ChildProcessJobTracker.Attach(proc);

                lock (_oauthLock) _activeOAuthProcess = proc;

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    return (false, "OAuth sign-in timed out or was cancelled (browser login did not finish).");
                }
                finally
                {
                    lock (_oauthLock) { if (ReferenceEquals(_activeOAuthProcess, proc)) _activeOAuthProcess = null; }
                }

                string err = await stderrTask;
                _ = await stdoutTask;

                if (proc.ExitCode == 0)
                    return (true, $"Connected '{safeRemote}' ({rcloneType}) successfully!");

                // Extract a clean 1-line error instead of dumping rclone's full --help usage block
                string cleanErr = err
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(l => l.Contains("Error:", StringComparison.OrdinalIgnoreCase) ||
                                         l.Contains("Fatal error:", StringComparison.OrdinalIgnoreCase))
                    ?? err.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
                    ?? "Unknown error";

                return (false, $"OAuth sign-in failed: {cleanErr.Trim()}");
            }
            catch (OperationCanceledException)
            {
                return (false, "OAuth sign-in cancelled.");
            }
            catch (Exception ex)
            {
                return (false, $"Could not connect account: {ex.Message}");
            }
        }

        public async Task<(bool Success, string Message)> InstallRcloneViaWingetAsync(CancellationToken ct = default)
        {
            if (!OperatingSystem.IsWindows())
                return (false, "Automatic WinGet installation is only available on Windows.");

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "winget",
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("install");
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add("--id");
                psi.ArgumentList.Add("Rclone.Rclone");
                psi.ArgumentList.Add("--accept-source-agreements");
                psi.ArgumentList.Add("--accept-package-agreements");

                using var proc = Process.Start(psi);
                if (proc == null) return (false, "WinGet is not available on this system.");

                var outTask = proc.StandardOutput.ReadToEndAsync(ct);
                var errTask = proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                _ = await outTask;
                string err = await errTask;

                RefreshAvailability();
                if (IsAvailable)
                    return (true, $"Installed rclone successfully ({_rclonePath}).");

                return (false, $"WinGet finished (code {proc.ExitCode}), but rclone.exe was not found yet. {err.Trim()}");
            }
            catch (Exception ex)
            {
                return (false, $"Failed to install rclone via WinGet: {ex.Message}");
            }
        }

        public async Task UploadFileAsync(
            CloudUploadItem item,
            CloudDeliveryTarget target,
            double maxSpeedMBps,
            IProgress<CloudProgressUpdate>? progress,
            CancellationToken ct)
        {
            if (!IsAvailable)
                throw new InvalidOperationException("rclone is not installed. Click 'Install rclone' in the Cloud Delivery tab first.");
            if (string.IsNullOrWhiteSpace(target.RcloneRemoteName))
                throw new InvalidOperationException("No connected rclone account selected for this Cloud Target.");

            string cleanRemote = (target.RcloneRemoteName ?? string.Empty).Trim().TrimEnd(':');
            if (!IsValidRemoteName(cleanRemote))
                throw new InvalidOperationException($"Invalid rclone account identifier '{target.RcloneRemoteName}'.");

            var parsed = ParseCloudFolderLink(target.RcloneFolderLink);
            string baseSub = !string.IsNullOrWhiteSpace(target.RcloneRemoteSubPath)
                ? SanitizeRelativeRemoteKey(target.RcloneRemoteSubPath)
                : SanitizeRelativeRemoteKey(parsed.RemoteSubPath ?? string.Empty);

            string relKey = SanitizeRelativeRemoteKey(item.RelativeTargetKey);
            if (string.IsNullOrWhiteSpace(relKey))
                throw new InvalidOperationException($"Rejected unsafe or empty cloud target key '{item.RelativeTargetKey}'.");

            string remoteFull = string.IsNullOrWhiteSpace(baseSub)
                ? $"{cleanRemote}:{relKey}"
                : $"{cleanRemote}:{baseSub}/{relKey}";

            var psi = CreateRclonePsi();
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(ConfigPath);
            psi.ArgumentList.Add("copyto");
            psi.ArgumentList.Add("--stats");
            psi.ArgumentList.Add("1s");
            psi.ArgumentList.Add("--use-json-log");
            psi.ArgumentList.Add("--stats-log-level");
            psi.ArgumentList.Add("NOTICE");

            if (!string.IsNullOrWhiteSpace(parsed.GoogleDriveFolderId))
            {
                psi.ArgumentList.Add("--drive-root-folder-id");
                psi.ArgumentList.Add(parsed.GoogleDriveFolderId);
            }

            if (maxSpeedMBps > 0.05)
            {
                psi.ArgumentList.Add("--bwlimit");
                psi.ArgumentList.Add($"{maxSpeedMBps.ToString("0.##", CultureInfo.InvariantCulture)}M");
            }

            // End-of-flags separator so a local file starting with '-' is never parsed as an rclone flag
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(item.SourceFilePath);
            psi.ArgumentList.Add(remoteFull);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start rclone upload process.");
            ChildProcessJobTracker.Attach(proc);
            using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });

            string lastError = string.Empty;
            var stderrTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    TryParseRcloneJsonProgress(line, item.SizeBytes, progress, ref lastError);
                }
            }, CancellationToken.None);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);

            await proc.WaitForExitAsync(ct);
            await stderrTask;
            _ = await stdoutTask;

            if (proc.ExitCode != 0)
            {
                throw new IOException($"rclone upload failed (exit {proc.ExitCode}): {(string.IsNullOrWhiteSpace(lastError) ? "check connection/permissions" : lastError)}");
            }

            progress?.Report(new CloudProgressUpdate(item.SizeBytes, item.SizeBytes, 100.0, 0));
        }

        private static void TryParseRcloneJsonProgress(string jsonLine, long totalBytes, IProgress<CloudProgressUpdate>? progress, ref string lastError)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonLine);
                var root = doc.RootElement;

                if (root.TryGetProperty("level", out var lvl) &&
                    string.Equals(lvl.GetString(), "error", StringComparison.OrdinalIgnoreCase) &&
                    root.TryGetProperty("msg", out var msg))
                {
                    lastError = msg.GetString() ?? lastError;
                }

                if (root.TryGetProperty("stats", out var stats))
                {
                    long bytes = stats.TryGetProperty("bytes", out var bEl) && bEl.TryGetInt64(out long b) ? b : 0;
                    double speedBps = stats.TryGetProperty("speed", out var sEl) && sEl.TryGetDouble(out double s) ? s : 0;
                    double pct = totalBytes > 0 ? Math.Clamp((double)bytes / totalBytes * 100.0, 0, 100) : 0;
                    progress?.Report(new CloudProgressUpdate(bytes, totalBytes, pct, speedBps / 1048576.0));
                }
            }
            catch { }
        }

        private static string? LocateRclone()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] directCandidates =
            {
                Path.Combine(AppContext.BaseDirectory, "rclone.exe"),
                Path.Combine(AppContext.BaseDirectory, "Tools", "rclone.exe"),
                Path.Combine(localApp, "FilmrauschDITSuite", "Tools", "rclone.exe")
            };

            foreach (var c in directCandidates)
            {
                if (File.Exists(c)) return c;
            }

            // Check PATH
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), "rclone.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
            }

            // Check WinGet packages folder directly (so newly installed rclone works immediately without restarting shell!)
            try
            {
                string wingetDir = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(wingetDir))
                {
                    foreach (var pkgDir in Directory.EnumerateDirectories(wingetDir, "Rclone.Rclone*"))
                    {
                        var found = Directory.EnumerateFiles(pkgDir, "rclone.exe", SearchOption.AllDirectories).FirstOrDefault();
                        if (!string.IsNullOrEmpty(found)) return found;
                    }
                }
            }
            catch { }

            return null;
        }

        private Task SaveRemoteViaEncryptedRcloneAsync(
            string remoteName,
            string rcloneType,
            string clientId,
            string clientSecret,
            string tokenJson,
            CancellationToken ct)
        {
            if (!IsAvailable)
            {
                CloudOAuthService.UpsertRcloneIniRemote(ConfigPath, remoteName, rcloneType, clientId, clientSecret, tokenJson);
                return Task.CompletedTask;
            }

            CloudOAuthService.UpsertRcloneIniRemoteIfUnencryptedOrViaCli(
                _rclonePath!,
                _dataDir,
                ConfigPath,
                remoteName,
                rcloneType,
                clientId,
                clientSecret,
                tokenJson);
            return Task.CompletedTask;
        }

        public static string SanitizeRelativeRemoteKey(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var segments = raw.Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(seg => seg != "." && seg != ".." && !seg.Contains('\0') && !seg.Contains('\r') && !seg.Contains('\n'))
                .ToList();
            return string.Join("/", segments);
        }
    }
}
