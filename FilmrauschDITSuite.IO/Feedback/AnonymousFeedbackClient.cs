using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FilmrauschDITSuite.IO.Feedback
{
    public sealed class AnonymousFeedbackTechnicalInfo
    {
        [JsonPropertyName("app_version")] public string AppVersion { get; set; } = string.Empty;
        [JsonPropertyName("os_version")] public string OsVersion { get; set; } = string.Empty;
        [JsonPropertyName("log_tail")] public string LogTail { get; set; } = string.Empty;
    }

    public sealed class AnonymousFeedbackPayload
    {
        [JsonPropertyName("category")] public string Category { get; set; } = "bug"; // bug | feature | other
        [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
        [JsonPropertyName("contact")] public string Contact { get; set; } = string.Empty;
        [JsonPropertyName("technical_info")] public AnonymousFeedbackTechnicalInfo? TechnicalInfo { get; set; }
        [JsonPropertyName("website")] public string WebsiteHoneypot { get; set; } = string.Empty;
    }

    public sealed record AnonymousFeedbackResult(bool Success, string Message, string? FeedbackId = null);

    /// <summary>
    /// Spec C11 &amp; Board 11: Anonymous feedback client posting directly to
    /// https://dit.filmrausch-production.com/api/v1/feedback.
    /// Zero GitHub login, zero mail client, zero secrets in app, zero usernames/paths/IPs sent.
    /// </summary>
    public sealed class AnonymousFeedbackClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly string _endpointUrl;

        public AnonymousFeedbackClient(string endpointUrl = "https://dit.filmrausch-production.com/api/v1/feedback", HttpMessageHandler? handler = null)
        {
            _endpointUrl = endpointUrl;
            _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(15);
        }

        public static string SanitizeLogText(string rawLog)
        {
            if (string.IsNullOrWhiteSpace(rawLog)) return string.Empty;
            // Strip Windows user profile paths (C:\Users\<name>\...) so no usernames or local paths leave the machine!
            string cleaned = Regex.Replace(rawLog, @"[A-Za-z]:\\Users\\[^\\\r\n]+", @"<USER_HOME>", RegexOptions.IgnoreCase);
            cleaned = Regex.Replace(cleaned, @"\b\d{1,3}(\.\d{1,3}){3}\b", "<IP>");
            return cleaned;
        }

        public static string FormatExactPreview(AnonymousFeedbackPayload payload)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"category: {payload.Category}");
            string msgPreview = string.IsNullOrWhiteSpace(payload.Message)
                ? "(empty — enter at least 5 characters)"
                : (payload.Message.Length > 120 ? payload.Message.Substring(0, 120) + "…" : payload.Message);
            sb.AppendLine($"message: {msgPreview}");
            sb.AppendLine($"contact: {(string.IsNullOrWhiteSpace(payload.Contact) ? "(none)" : payload.Contact)}");
            if (payload.TechnicalInfo != null)
            {
                sb.AppendLine($"app: {payload.TechnicalInfo.AppVersion}");
                sb.AppendLine($"windows: {payload.TechnicalInfo.OsVersion}");
                int logLines = string.IsNullOrWhiteSpace(payload.TechnicalInfo.LogTail)
                    ? 0
                    : payload.TechnicalInfo.LogTail.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                sb.AppendLine($"log: last {logLines} sanitized line(s)");
            }
            return sb.ToString().TrimEnd();
        }

        public async Task<AnonymousFeedbackResult> SendAsync(AnonymousFeedbackPayload payload, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(payload.Message) || payload.Message.Trim().Length < 5)
                return new AnonymousFeedbackResult(false, "Please enter a message (at least 5 characters).");

            payload.WebsiteHoneypot = string.Empty; // Real app always sends empty honeypot
            if (payload.TechnicalInfo != null)
            {
                payload.TechnicalInfo.LogTail = SanitizeLogText(payload.TechnicalInfo.LogTail);
            }

            try
            {
                string json = JsonSerializer.Serialize(payload);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(_endpointUrl, content, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);

                if (resp.IsSuccessStatusCode)
                {
                    string? fbId = null;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("feedback_id", out var fp)) fbId = fp.GetString();
                    }
                    catch { }
                    return new AnonymousFeedbackResult(true, "Thank you! Feedback sent anonymously.", fbId);
                }

                return new AnonymousFeedbackResult(false, $"Server returned {(int)resp.StatusCode} ({resp.ReasonPhrase}). Your text is kept.");
            }
            catch
            {
                return new AnonymousFeedbackResult(false, "No connection to the feedback server. Your text is kept.");
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
