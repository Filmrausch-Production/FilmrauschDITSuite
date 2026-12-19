using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Sharing;

namespace FilmrauschDITSuite.IO.Sharing
{
    public sealed class ShareApiResponse<T>
    {
        public bool Success { get; init; }
        public HttpStatusCode StatusCode { get; init; }
        public string ErrorCode { get; init; } = string.Empty;
        public string ErrorMessage { get; init; } = string.Empty;
        public int? CurrentVersion { get; init; }
        public long? ServerTimeUtc { get; init; }
        public T? Data { get; init; }
    }

    public sealed class ShareCreateResult
    {
        [JsonPropertyName("share_id")] public string ShareId { get; set; } = string.Empty;
        [JsonPropertyName("project_id")] public string ProjectId { get; set; } = string.Empty;
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("key_epoch")] public int KeyEpoch { get; set; }
    }

    public sealed class ShareSnapshotResult
    {
        [JsonPropertyName("share_id")] public string ShareId { get; set; } = string.Empty;
        [JsonPropertyName("project_id")] public string ProjectId { get; set; } = string.Empty;
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("snapshot_version")] public int SnapshotVersion { get; set; }
        [JsonPropertyName("key_epoch")] public int KeyEpoch { get; set; }
        [JsonPropertyName("role")] public string Role { get; set; } = "readonly";
        [JsonPropertyName("snapshot")] public EncryptedEnvelope Snapshot { get; set; } = new();
    }

    public sealed class ShareOpItem
    {
        [JsonPropertyName("op_id")] public string OpId { get; set; } = string.Empty;
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("base_version")] public int BaseVersion { get; set; }
        [JsonPropertyName("key_epoch")] public int KeyEpoch { get; set; }
        [JsonPropertyName("author_device_id")] public string AuthorDeviceId { get; set; } = string.Empty;
        [JsonPropertyName("is_slot_hwid_change")] public bool IsSlotHwidChange { get; set; }
        [JsonPropertyName("payload")] public EncryptedEnvelope Payload { get; set; } = new();
    }

    public sealed class ShareOpsResult
    {
        [JsonPropertyName("share_id")] public string ShareId { get; set; } = string.Empty;
        [JsonPropertyName("current_version")] public int CurrentVersion { get; set; }
        [JsonPropertyName("key_epoch")] public int KeyEpoch { get; set; }
        [JsonPropertyName("role")] public string Role { get; set; } = "readonly";
        [JsonPropertyName("requires_snapshot")] public bool RequiresSnapshot { get; set; }
        [JsonPropertyName("ops")] public List<ShareOpItem> Ops { get; set; } = new();
    }

    public sealed class ShareDeviceEntry
    {
        [JsonPropertyName("device_id")] public string DeviceId { get; set; } = string.Empty;
        [JsonPropertyName("public_key_fingerprint")] public string PublicKeyFingerprint { get; set; } = string.Empty;
        [JsonPropertyName("role")] public string Role { get; set; } = "readonly";
        [JsonPropertyName("status")] public string Status { get; set; } = "active";
        [JsonPropertyName("last_seen_utc")] public string LastSeenUtc { get; set; } = string.Empty;
        [JsonPropertyName("is_online")] public bool IsOnline { get; set; }
    }

    public sealed class ShareDevicesResult
    {
        [JsonPropertyName("share_id")] public string ShareId { get; set; } = string.Empty;
        [JsonPropertyName("devices")] public List<ShareDeviceEntry> Devices { get; set; } = new();
    }

    public sealed class PushVersionEvent
    {
        [JsonPropertyName("event")] public string Event { get; set; } = "version_updated";
        [JsonPropertyName("share_id")] public string ShareId { get; set; } = string.Empty;
        [JsonPropertyName("project_id")] public string ProjectId { get; set; } = string.Empty;
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("is_slot_hwid_change")] public bool IsSlotHwidChange { get; set; }
    }

    /// <summary>
    /// Signed HTTP + SSE Live Sync client for https://dit.filmrausch-production.com/api/v1.
    /// Accepts an injectable HttpMessageHandler for deterministic in-process client/server contract tests (E8).
    /// </summary>
    public sealed class ProjectShareClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly string _baseUrl;
        private readonly DeviceIdentity _identity;
        private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

        public ProjectShareClient(DeviceIdentity identity, string baseUrl = "https://dit.filmrausch-production.com", HttpMessageHandler? handler = null)
        {
            _identity = identity;
            _baseUrl = baseUrl.TrimEnd('/');
            _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(25);
        }

        public Task<ShareApiResponse<JsonElement>> RegisterDeviceAsync(string appVersion, CancellationToken ct = default)
        {
            var body = new
            {
                device_id = _identity.DeviceId,
                public_key = _identity.PublicKeyBase64Url,
                app_version = appVersion
            };
            return SendSignedAsync<JsonElement>(HttpMethod.Post, "/api/v1/devices/register", body, ct);
        }

        public Task<ShareApiResponse<ShareCreateResult>> CreateShareAsync(
            string projectId,
            string defaultImportRole,
            bool hasExtraPassword,
            DateTime? expiresUtc,
            EncryptedEnvelope initialSnapshot,
            CancellationToken ct = default)
        {
            var body = new
            {
                project_id = projectId,
                default_import_role = defaultImportRole,
                has_extra_password = hasExtraPassword,
                expires_utc = expiresUtc?.ToString("O"),
                key_epoch = initialSnapshot.KeyEpoch,
                initial_snapshot = initialSnapshot
            };
            return SendSignedAsync<ShareCreateResult>(HttpMethod.Post, "/api/v1/shares", body, ct);
        }

        public Task<ShareApiResponse<ShareSnapshotResult>> FetchSnapshotAsync(string shareId, CancellationToken ct = default)
            => SendSignedAsync<ShareSnapshotResult>(HttpMethod.Get, $"/api/v1/shares/{Uri.EscapeDataString(shareId)}/snapshot", null, ct);

        public Task<ShareApiResponse<ShareOpItem>> PushDeltaAsync(
            string shareId,
            string opId,
            int baseVersion,
            bool isSlotHwidChange,
            EncryptedEnvelope payload,
            EncryptedEnvelope? optionalSnapshot = null,
            CancellationToken ct = default)
        {
            var body = new
            {
                op_id = opId,
                base_version = baseVersion,
                key_epoch = payload.KeyEpoch,
                is_slot_hwid_change = isSlotHwidChange,
                payload,
                optional_snapshot = optionalSnapshot
            };
            return SendSignedAsync<ShareOpItem>(HttpMethod.Post, $"/api/v1/shares/{Uri.EscapeDataString(shareId)}/ops", body, ct);
        }

        public Task<ShareApiResponse<ShareOpsResult>> FetchDeltasSinceAsync(string shareId, int sinceVersion, int limit = 50, CancellationToken ct = default)
            => SendSignedAsync<ShareOpsResult>(HttpMethod.Get, $"/api/v1/shares/{Uri.EscapeDataString(shareId)}/ops?since={sinceVersion}&limit={limit}", null, ct);

        public Task<ShareApiResponse<ShareDevicesResult>> ListDevicesAsync(string shareId, CancellationToken ct = default)
            => SendSignedAsync<ShareDevicesResult>(HttpMethod.Get, $"/api/v1/shares/{Uri.EscapeDataString(shareId)}/devices", null, ct);

        public Task<ShareApiResponse<JsonElement>> RevokeDeviceAsync(string shareId, string targetDeviceId, CancellationToken ct = default)
            => SendSignedAsync<JsonElement>(HttpMethod.Delete, $"/api/v1/shares/{Uri.EscapeDataString(shareId)}/devices/{Uri.EscapeDataString(targetDeviceId)}", null, ct);

        public Task<ShareApiResponse<JsonElement>> RotateKeyAsync(string shareId, int newKeyEpoch, EncryptedEnvelope reencryptedSnapshot, CancellationToken ct = default)
            => SendSignedAsync<JsonElement>(HttpMethod.Post, $"/api/v1/shares/{Uri.EscapeDataString(shareId)}/rotate-key", new { new_key_epoch = newKeyEpoch, reencrypted_snapshot = reencryptedSnapshot }, ct);

        public Task<ShareApiResponse<JsonElement>> RevokeShareAsync(string shareId, CancellationToken ct = default)
            => SendSignedAsync<JsonElement>(HttpMethod.Delete, $"/api/v1/shares/{Uri.EscapeDataString(shareId)}", null, ct);

        /// <summary>
        /// Subscribes to the SSE push channel (/api/v1/shares/{shareId}/events) and invokes onEvent
        /// whenever a new version notification arrives. Returns false if the stream disconnected so caller can backoff/poll.
        /// </summary>
        public async Task<bool> ListenSseEventsAsync(string shareId, Action<PushVersionEvent> onEvent, CancellationToken ct)
        {
            string path = $"/api/v1/shares/{Uri.EscapeDataString(shareId)}/events";
            using var req = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
            req.Headers.Accept.ParseAdd("text/event-stream");
            foreach (var kv in ProjectShareCrypto.BuildSignedHeaders(_identity, "GET", path, Array.Empty<byte>()))
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return false;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string currentEvent = "version_updated";
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct);
                if (line == null) break;
                if (line.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                {
                    currentEvent = line.Substring(6).Trim();
                }
                else if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    string json = line.Substring(5).Trim();
                    try
                    {
                        var evt = JsonSerializer.Deserialize<PushVersionEvent>(json, JsonOpts);
                        if (evt != null)
                        {
                            evt.Event = currentEvent;
                            onEvent(evt);
                        }
                    }
                    catch { }
                }
            }
            return true;
        }

        private async Task<ShareApiResponse<T>> SendSignedAsync<T>(HttpMethod method, string pathAndQuery, object? bodyObj, CancellationToken ct)
        {
            byte[] rawBody = bodyObj != null
                ? JsonSerializer.SerializeToUtf8Bytes(bodyObj, JsonOpts)
                : Array.Empty<byte>();

            using var req = new HttpRequestMessage(method, _baseUrl + pathAndQuery);
            if (bodyObj != null)
                req.Content = new ByteArrayContent(rawBody) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } } };

            var signedHeaders = ProjectShareCrypto.BuildSignedHeaders(_identity, method.Method, pathAndQuery, rawBody);
            foreach (var kv in signedHeaders)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            try
            {
                using var resp = await _http.SendAsync(req, ct);
                string respText = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    T? data = string.IsNullOrWhiteSpace(respText) ? default : JsonSerializer.Deserialize<T>(respText, JsonOpts);
                    return new ShareApiResponse<T> { Success = true, StatusCode = resp.StatusCode, Data = data };
                }

                string errCode = resp.StatusCode.ToString();
                string errMsg = respText;
                int? curVer = null;
                long? srvTime = null;
                try
                {
                    using var doc = JsonDocument.Parse(respText);
                    if (doc.RootElement.TryGetProperty("error", out var ep)) errCode = ep.GetString() ?? errCode;
                    if (doc.RootElement.TryGetProperty("message", out var mp)) errMsg = mp.GetString() ?? errMsg;
                    if (doc.RootElement.TryGetProperty("current_version", out var vp) && vp.TryGetInt32(out int v)) curVer = v;
                    if (doc.RootElement.TryGetProperty("server_time_utc", out var tp) && tp.TryGetInt64(out long t)) srvTime = t;
                }
                catch { }

                return new ShareApiResponse<T>
                {
                    Success = false,
                    StatusCode = resp.StatusCode,
                    ErrorCode = errCode,
                    ErrorMessage = errMsg,
                    CurrentVersion = curVer,
                    ServerTimeUtc = srvTime
                };
            }
            catch (Exception ex)
            {
                return new ShareApiResponse<T>
                {
                    Success = false,
                    StatusCode = HttpStatusCode.ServiceUnavailable,
                    ErrorCode = "network_error",
                    ErrorMessage = ex.Message
                };
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
