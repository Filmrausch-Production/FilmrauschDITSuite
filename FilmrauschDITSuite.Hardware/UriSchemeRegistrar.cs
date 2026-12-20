using System;
using System.IO;
using Microsoft.Win32;

namespace FilmrauschDITSuite.Hardware
{
    /// <summary>
    /// Registers the per-user Windows URI protocol handler (HKCU\Software\Classes\filmrausch-dit)
    /// without requiring administrator/UAC privileges, and parses incoming filmrausch-dit:// deep links.
    /// </summary>
    public static class UriSchemeRegistrar
    {
        public const string SchemeName = "filmrausch-dit";

        /// <summary>
        /// Ensures HKCU\Software\Classes\filmrausch-dit points to the current executable.
        /// Safe to call on every startup; no-ops gracefully on non-Windows or restricted environments.
        /// </summary>
        public static bool EnsureRegistered(string? executablePath = null)
        {
            if (!OperatingSystem.IsWindows()) return false;

            try
            {
                string? exe = !string.IsNullOrWhiteSpace(executablePath)
                    ? executablePath
                    : Environment.ProcessPath;

                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                    return false;

                // Avoid registering dotnet.exe when launched via `dotnet run` during development
                if (Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                    return false;

                using var schemeKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{SchemeName}");
                if (schemeKey == null) return false;

                schemeKey.SetValue(string.Empty, "URL:Filmrausch DIT Suite Protocol");
                schemeKey.SetValue("URL Protocol", string.Empty);

                using (var iconKey = schemeKey.CreateSubKey("DefaultIcon"))
                {
                    iconKey?.SetValue(string.Empty, $"\"{exe}\",0");
                }

                using (var cmdKey = schemeKey.CreateSubKey(@"shell\open\command"))
                {
                    cmdKey?.SetValue(string.Empty, $"\"{exe}\" \"%1\"");
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Extracts and validates the HTTPS share URL (including client-side #k=... fragment)
        /// from a filmrausch-dit://import?url=<encoded> deep link.
        /// </summary>
        public static bool TryExtractShareUrlFromDeepLink(string? rawDeepLink, out string shareUrl)
        {
            shareUrl = string.Empty;
            if (string.IsNullOrWhiteSpace(rawDeepLink)) return false;

            string trimmed = rawDeepLink.Trim();
            if (!trimmed.StartsWith($"{SchemeName}://", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                return false;

            // Accept filmrausch-dit://import?url=...
            if (!string.Equals(uri.Host, "import", StringComparison.OrdinalIgnoreCase))
                return false;

            string query = uri.Query.TrimStart('?');
            if (string.IsNullOrWhiteSpace(query)) return false;

            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string key = part[..eq];
                if (!string.Equals(key, "url", StringComparison.OrdinalIgnoreCase)) continue;

                string decoded = Uri.UnescapeDataString(part[(eq + 1)..]);
                if (Uri.TryCreate(decoded, UriKind.Absolute, out var target) &&
                    string.Equals(target.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    shareUrl = decoded;
                    return true;
                }
            }

            return false;
        }
    }
}
