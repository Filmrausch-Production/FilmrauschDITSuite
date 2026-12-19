using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Security;
using FilmrauschDITSuite.IO.Media;

namespace FilmrauschDITSuite.IO.Cloud
{
    public sealed record NativeOAuthResult(bool Success, string Message);

    /// <summary>
    /// Built-in Filmrausch DIT Suite OAuth 2.0 Desktop App credentials.
    /// Reads compile-time AssemblyMetadata (baked in by GitHub Actions secrets or local .env.local)
    /// with runtime environment-variable fallback — zero secrets committed to git, 1-click sign-in for end users!
    /// </summary>
    public static class CloudOAuthAppCredentials
    {
        public static string GoogleClientId => Resolve("FilmrauschGDriveClientId", "FILMRAUSCH_GDRIVE_CLIENT_ID");
        public static string GoogleClientSecret => Resolve("FilmrauschGDriveClientSecret", "FILMRAUSCH_GDRIVE_CLIENT_SECRET");
        public static string DropboxClientId => Resolve("FilmrauschDropboxClientId", "FILMRAUSCH_DROPBOX_CLIENT_ID");
        public static string OneDriveClientId => Resolve("FilmrauschOneDriveClientId", "FILMRAUSCH_ONEDRIVE_CLIENT_ID");

        private static string Resolve(string assemblyMetadataKey, string envVarName)
        {
            string? envVal = Environment.GetEnvironmentVariable(envVarName);
            if (!string.IsNullOrWhiteSpace(envVal)) return envVal.Trim();

            try
            {
                foreach (var attr in System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(CloudOAuthAppCredentials).Assembly))
                {
                    if (string.Equals(attr.Key, assemblyMetadataKey, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(attr.Value))
                    {
                        return attr.Value.Trim();
                    }
                }
            }
            catch { }

            return string.Empty;
        }
    }

    /// <summary>
    /// Native C# OAuth 2.0 + PKCE Loopback authentication service for Google Drive, Dropbox, and OneDrive.
    /// Binds to a dynamically allocated free 127.0.0.1 port (zero port 53682 collisions!), opens the system
    /// browser, displays a branded Filmrausch confirmation page, exchanges the authorization code for an
    /// access + refresh token, and writes the remote directly into Filmrausch's isolated rclone.conf.
    /// </summary>
    public sealed class CloudOAuthService
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

        public static bool HasBuiltInCredentials(string providerKind) => providerKind.ToLowerInvariant() switch
        {
            "drive" => !string.IsNullOrWhiteSpace(CloudOAuthAppCredentials.GoogleClientId),
            "dropbox" => !string.IsNullOrWhiteSpace(CloudOAuthAppCredentials.DropboxClientId),
            "onedrive" => !string.IsNullOrWhiteSpace(CloudOAuthAppCredentials.OneDriveClientId),
            _ => false
        };

        public async Task<NativeOAuthResult> SignInAndSaveRemoteAsync(
            string configPath,
            string remoteName,
            string providerKind,
            string? overrideClientId,
            string? overrideClientSecret,
            Func<string, string, string, string, string, CancellationToken, Task>? saveRemoteViaRcloneAsync = null,
            CancellationToken ct = default)
        {
            string kind = providerKind.Trim().ToLowerInvariant();
            (string clientId, string clientSecret, string authEndpoint, string tokenEndpoint, string scope, string rcloneType) = kind switch
            {
                "drive" => (
                    !string.IsNullOrWhiteSpace(overrideClientId) ? overrideClientId.Trim() : CloudOAuthAppCredentials.GoogleClientId,
                    !string.IsNullOrWhiteSpace(overrideClientSecret) ? overrideClientSecret.Trim() : CloudOAuthAppCredentials.GoogleClientSecret,
                    "https://accounts.google.com/o/oauth2/v2/auth",
                    "https://oauth2.googleapis.com/token",
                    "https://www.googleapis.com/auth/drive",
                    "drive"),
                "dropbox" => (
                    !string.IsNullOrWhiteSpace(overrideClientId) ? overrideClientId.Trim() : CloudOAuthAppCredentials.DropboxClientId,
                    !string.IsNullOrWhiteSpace(overrideClientSecret) ? overrideClientSecret.Trim() : string.Empty,
                    "https://www.dropbox.com/oauth2/authorize",
                    "https://api.dropboxapi.com/oauth2/token",
                    string.Empty,
                    "dropbox"),
                "onedrive" => (
                    !string.IsNullOrWhiteSpace(overrideClientId) ? overrideClientId.Trim() : CloudOAuthAppCredentials.OneDriveClientId,
                    !string.IsNullOrWhiteSpace(overrideClientSecret) ? overrideClientSecret.Trim() : string.Empty,
                    "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
                    "https://login.microsoftonline.com/common/oauth2/v2.0/token",
                    "Files.ReadWrite.All offline_access",
                    "onedrive"),
                _ => (string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty)
            };

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(authEndpoint))
            {
                return new NativeOAuthResult(false, "NO_CLIENT_ID");
            }

            // 1. Pick a guaranteed-free dynamic loopback port (zero port 53682 conflicts!)
            int port = GetFreeLoopbackPort();
            string redirectUri = $"http://127.0.0.1:{port}/callback/";

            // 2. Generate PKCE code_verifier & S256 code_challenge + anti-CSRF state
            string verifier = GenerateRandomUrlSafeToken(32);
            string challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            string state = GenerateRandomUrlSafeToken(16);

            var query = new List<string>
            {
                $"client_id={Uri.EscapeDataString(clientId)}",
                $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
                "response_type=code",
                $"state={Uri.EscapeDataString(state)}",
                $"code_challenge={Uri.EscapeDataString(challenge)}",
                "code_challenge_method=S256"
            };
            if (!string.IsNullOrEmpty(scope))
                query.Add($"scope={Uri.EscapeDataString(scope)}");
            if (kind == "drive")
            {
                query.Add("access_type=offline");
                query.Add("prompt=consent");
            }
            else if (kind == "dropbox")
            {
                query.Add("token_access_type=offline");
            }

            string authUrl = $"{authEndpoint}?{string.Join("&", query)}";

            using var listener = new HttpListener();
            listener.Prefixes.Add(redirectUri);
            listener.Start();

            try
            {
                // 3. Open system browser to provider's sign-in screen
                Process.Start(new ProcessStartInfo { FileName = authUrl, UseShellExecute = true });

                // 4. Wait up to 3 minutes for the actual OAuth callback (ignoring /favicon.ico or browser preflights!)
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
                using var reg = timeoutCts.Token.Register(() => { try { listener.Stop(); } catch { } });

                HttpListenerContext? ctx = null;
                string? returnedState = null;
                string? code = null;
                string? oauthError = null;

                while (true)
                {
                    HttpListenerContext candidate;
                    try
                    {
                        candidate = await listener.GetContextAsync();
                    }
                    catch when (timeoutCts.IsCancellationRequested)
                    {
                        return new NativeOAuthResult(false, "Sign-in timed out or was cancelled before completing in the browser.");
                    }
                    catch (Exception ex)
                    {
                        return new NativeOAuthResult(false, $"Local OAuth callback listener error: {ex.Message}");
                    }

                    returnedState = candidate.Request.QueryString["state"];
                    code = candidate.Request.QueryString["code"];
                    oauthError = candidate.Request.QueryString["error"];

                    // Ignore browser preflight / favicon requests that carry neither code nor error
                    if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(oauthError))
                    {
                        try
                        {
                            candidate.Response.StatusCode = 204;
                            candidate.Response.Close();
                        }
                        catch { }
                        continue;
                    }

                    ctx = candidate;
                    break;
                }

                bool stateValid = !string.IsNullOrEmpty(returnedState) &&
                                  CryptographicOperations.FixedTimeEquals(
                                      Encoding.UTF8.GetBytes(returnedState),
                                      Encoding.UTF8.GetBytes(state));

                if (!string.IsNullOrEmpty(oauthError) || string.IsNullOrEmpty(code) || !stateValid)
                {
                    await WriteBrowserHtmlAsync(ctx.Response, success: false,
                        !string.IsNullOrEmpty(oauthError) ? $"Sign-in was declined ({oauthError})." : "Invalid OAuth callback state.");
                    return new NativeOAuthResult(false, $"Browser sign-in did not succeed: {oauthError ?? "cancelled or state mismatch"}");
                }

                // 5. Exchange authorization code for access_token + refresh_token
                var form = new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["code"] = code,
                    ["redirect_uri"] = redirectUri,
                    ["grant_type"] = "authorization_code",
                    ["code_verifier"] = verifier
                };
                if (!string.IsNullOrWhiteSpace(clientSecret))
                {
                    form["client_secret"] = clientSecret;
                }

                HttpResponseMessage tokenResp;
                string tokenJson;
                try
                {
                    tokenResp = await Http.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), ct);
                    tokenJson = await tokenResp.Content.ReadAsStringAsync(ct);
                }
                catch (Exception ex)
                {
                    await WriteBrowserHtmlAsync(ctx.Response, success: false, "Network error during OAuth token exchange.");
                    return new NativeOAuthResult(false, $"Token exchange network failure: {ex.Message}");
                }

                using (tokenResp)
                {
                    if (!tokenResp.IsSuccessStatusCode)
                    {
                        await WriteBrowserHtmlAsync(ctx.Response, success: false, "Token exchange failed. Please return to Filmrausch DIT Suite.");
                        return new NativeOAuthResult(false, $"Token exchange failed (HTTP {(int)tokenResp.StatusCode}).");
                    }
                }

                using var doc = JsonDocument.Parse(tokenJson);
                var root = doc.RootElement;
                string accessToken = root.TryGetProperty("access_token", out var at) ? (at.GetString() ?? "") : "";
                string refreshToken = root.TryGetProperty("refresh_token", out var rt) ? (rt.GetString() ?? "") : "";
                string tokenType = root.TryGetProperty("token_type", out var tt) ? (tt.GetString() ?? "Bearer") : "Bearer";
                int expiresIn = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out int sec) ? sec : 3599;

                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    await WriteBrowserHtmlAsync(ctx.Response, success: false, "Provider did not return an access token.");
                    return new NativeOAuthResult(false, "OAuth provider did not return an access token.");
                }

                // 6. Write rclone-compatible token JSON directly into Filmrausch's isolated rclone.conf
                var rcloneToken = JsonSerializer.Serialize(new
                {
                    access_token = accessToken,
                    token_type = tokenType,
                    refresh_token = refreshToken,
                    expiry = DateTime.UtcNow.AddSeconds(expiresIn).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ")
                });

                if (saveRemoteViaRcloneAsync != null)
                {
                    await saveRemoteViaRcloneAsync(remoteName, rcloneType, clientId, clientSecret, rcloneToken, ct);
                }
                else
                {
                    UpsertRcloneIniRemote(configPath, remoteName, rcloneType, clientId, clientSecret, rcloneToken);
                }

                await WriteBrowserHtmlAsync(ctx.Response, success: true,
                    $"Account '{remoteName}' is now connected to Filmrausch DIT Suite. You can close this browser tab.");

                return new NativeOAuthResult(true, $"Connected '{remoteName}' cleanly via native OAuth 2.0!");
            }
            finally
            {
                try { listener.Close(); } catch { }
            }
        }

        public static void UpsertRcloneIniRemoteIfUnencryptedOrViaCli(
            string rclonePath,
            string dataDir,
            string configPath,
            string remoteName,
            string rcloneType,
            string clientId,
            string clientSecret,
            string tokenJson)
        {
            string pass = DpapiSecretProtector.GetOrCreateRcloneConfigPassphrase(dataDir);

            // Decrypt temporarily if already encrypted, upsert cleanly without exposing token on CLI args, then re-encrypt!
            bool wasEncrypted = false;
            if (File.Exists(configPath))
            {
                try
                {
                    wasEncrypted = System.Linq.Enumerable.Any(
                        System.Linq.Enumerable.Take(File.ReadLines(configPath), 10),
                        l => l.Contains("RCLONE_ENCRYPT_V0", StringComparison.Ordinal));
                }
                catch { }
            }

            if (wasEncrypted && File.Exists(rclonePath))
            {
                RunRcloneConfigCryptCmd(rclonePath, configPath, pass, new[] { "config", "encryption", "remove" });
            }

            try
            {
                UpsertRcloneIniRemote(configPath, remoteName, rcloneType, clientId, clientSecret, tokenJson);
            }
            finally
            {
                if (File.Exists(rclonePath))
                {
                    RunRcloneConfigCryptCmd(
                        rclonePath,
                        configPath,
                        pass,
                        new[] { "config", "encryption", "set", "--password-command", "cmd /c echo %RCLONE_CONFIG_PASS%" });
                }
            }
        }

        private static void RunRcloneConfigCryptCmd(string rclonePath, string configPath, string pass, string[] subArgs)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = rclonePath,
                    WorkingDirectory = Path.GetTempPath(),
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.Environment["RCLONE_CONFIG_PASS"] = pass;
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(configPath);
                foreach (var a in subArgs) psi.ArgumentList.Add(a);

                using var proc = Process.Start(psi);
                if (proc == null) return;
                ChildProcessJobTracker.Attach(proc);
                try { proc.StandardInput.Close(); } catch { }
                var o = proc.StandardOutput.ReadToEndAsync();
                var e = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(3000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
                _ = o.Exception;
                _ = e.Exception;
            }
            catch { }
        }

        private static string SanitizeIniValue(string? val)
            => string.IsNullOrEmpty(val) ? string.Empty : val.Replace("\r", string.Empty).Replace("\n", string.Empty);

        private static string SanitizeIniHeader(string? name)
            => SanitizeIniValue(name).Replace("[", string.Empty).Replace("]", string.Empty).Trim();

        public static void UpsertRcloneIniRemote(
            string configPath,
            string remoteName,
            string rcloneType,
            string clientId,
            string clientSecret,
            string tokenJson)
        {
            string safeHeader = SanitizeIniHeader(remoteName);
            if (string.IsNullOrWhiteSpace(safeHeader)) safeHeader = "filmrausch_cloud";

            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            var sections = new List<(string Header, List<string> Lines)>();

            if (File.Exists(configPath))
            {
                string currentHeader = string.Empty;
                var currentLines = new List<string>();
                foreach (var rawLine in File.ReadAllLines(configPath))
                {
                    string trimmed = rawLine.Trim();
                    if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                    {
                        if (!string.IsNullOrEmpty(currentHeader) || currentLines.Count > 0)
                            sections.Add((currentHeader, currentLines));
                        currentHeader = trimmed.Substring(1, trimmed.Length - 2).Trim();
                        currentLines = new List<string>();
                    }
                    else
                    {
                        currentLines.Add(rawLine);
                    }
                }
                if (!string.IsNullOrEmpty(currentHeader) || currentLines.Count > 0)
                    sections.Add((currentHeader, currentLines));
            }

            sections.RemoveAll(s => string.Equals(s.Header, safeHeader, StringComparison.OrdinalIgnoreCase));

            var newLines = new List<string>
            {
                $"type = {SanitizeIniValue(rcloneType)}",
                $"client_id = {SanitizeIniValue(clientId)}"
            };
            if (!string.IsNullOrWhiteSpace(clientSecret))
                newLines.Add($"client_secret = {SanitizeIniValue(clientSecret)}");
            if (rcloneType == "drive")
                newLines.Add("scope = drive");
            newLines.Add($"token = {SanitizeIniValue(tokenJson)}");
            newLines.Add(string.Empty);

            sections.Add((safeHeader, newLines));

            var sb = new StringBuilder();
            foreach (var sec in sections)
            {
                if (!string.IsNullOrEmpty(sec.Header))
                    sb.AppendLine($"[{sec.Header}]");
                foreach (var l in sec.Lines)
                    sb.AppendLine(l);
            }

            string tmp = $"{configPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, sb.ToString());
            File.Move(tmp, configPath, overwrite: true);
        }

        private static async Task WriteBrowserHtmlAsync(HttpListenerResponse response, bool success, string message)
        {
            try
            {
                string accent = success ? "#10B981" : "#EF4444";
                string heading = success ? "Sign-In Complete" : "Sign-In Not Completed";
                string html = $@"<!DOCTYPE html>
<html><head><meta charset=""utf-8""><title>Filmrausch DIT Suite</title>
<style>
body {{ background:#05080C; color:#E8ECEF; font-family:'Segoe UI',sans-serif; display:flex; align-items:center; justify-content:center; height:100vh; margin:0; }}
.card {{ background:#0A1118; border:1px solid #2A2A2A; border-top:3px solid {accent}; border-radius:10px; padding:32px 40px; max-width:460px; text-align:center; box-shadow:0 16px 40px rgba(0,0,0,0.6); }}
h1 {{ color:#DFCA9B; font-size:20px; letter-spacing:2px; margin:0 0 8px 0; }}
h2 {{ color:{accent}; font-size:17px; margin:0 0 14px 0; }}
p {{ color:#9EC3E8; font-size:13.5px; line-height:1.5; margin:0; }}
</style></head>
<body><div class=""card""><h1>FILMRAUSCH DIT SUITE</h1><h2>{heading}</h2><p>{WebUtility.HtmlEncode(message)}</p></div></body></html>";

                byte[] bytes = Encoding.UTF8.GetBytes(
                    html.Replace("</body>", "<script>try{history.replaceState({},document.title,'/');}catch(e){}</script></body>", StringComparison.Ordinal));
                response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                response.Headers["Pragma"] = "no-cache";
                response.ContentType = "text/html; charset=utf-8";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes);
                response.OutputStream.Close();
            }
            catch { }
        }

        private static int GetFreeLoopbackPort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        private static string GenerateRandomUrlSafeToken(int byteLength)
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(byteLength);
            return Base64UrlEncode(bytes);
        }

        private static string Base64UrlEncode(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
