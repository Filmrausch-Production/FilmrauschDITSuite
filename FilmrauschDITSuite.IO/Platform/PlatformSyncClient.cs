using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.Core.Sharing;
using FilmrauschDITSuite.IO.Sharing;

namespace FilmrauschDITSuite.IO.Platform
{
    public sealed class PlatformApiResult<T>
    {
        public bool IsSuccess { get; init; }
        public int StatusCode { get; init; }
        public T? Data { get; init; }
        public string ErrorCode { get; init; } = string.Empty;
        public string ErrorMessage { get; init; } = string.Empty;
    }

    /// <summary>
    /// Signed HTTP client for Filmrausch Web Production Platform Sync v2.0 (/api/v1/platform/*).
    /// Reuses the exact v1.2 Ed25519 X-FR-* device signing contract and implements
    /// hash-of-hashes multipart signing for Daily PDF Report uploads (25 MiB cap).
    /// </summary>
    public sealed class PlatformSyncClient : IDisposable
    {
        public const long MaxPdfSizeBytes = 25L * 1024 * 1024; // 26,214,400 bytes (frozen contract)

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly DeviceIdentity _identity;
        private readonly string _baseUrl;

        public PlatformSyncClient(
            DeviceIdentity identity,
            string baseUrl = "https://dit.filmrausch-production.com",
            HttpMessageHandler? handler = null)
        {
            _identity = identity ?? throw new ArgumentNullException(nameof(identity));
            _baseUrl = (baseUrl ?? "https://dit.filmrausch-production.com").TrimEnd('/');
            _ownsHttp = handler == null;
            _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(60);
        }

        public static string NormalizePairingCode(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (!char.IsWhiteSpace(c) && c != '-')
                    sb.Append(char.ToUpperInvariant(c));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Ensures the device Ed25519 public key is registered on the server before calling /api/v1/platform/pair.
        /// </summary>
        public async Task<PlatformApiResult<PlatformPairResponse>> PairDeviceAsync(
            string pairingCode,
            string desktopProjectId,
            string desktopProjectName,
            string appVersion,
            CancellationToken ct = default)
        {
            string normalized = NormalizePairingCode(pairingCode);
            if (string.IsNullOrWhiteSpace(normalized))
                return Fail<PlatformPairResponse>(400, "invalid_pairing_code", "Please enter a valid 8-character pairing code from the Web Platform.");

            // Best-effort idempotent device registration first (201 new / 200 already registered)
            await EnsureDeviceRegisteredAsync(appVersion, ct);

            var payload = new PlatformPairRequest
            {
                PairingCode = normalized,
                DesktopProjectId = desktopProjectId ?? string.Empty,
                DesktopProjectName = desktopProjectName ?? string.Empty,
                AppVersion = string.IsNullOrWhiteSpace(appVersion) ? "1.2.2" : appVersion
            };
            return await SendSignedJsonAsync<PlatformPairResponse>(HttpMethod.Post, "/api/v1/platform/pair", payload, ct);
        }

        public Task<PlatformApiResult<PlatformProjectContextResponse>> PullProjectContextAsync(
            string projectPublicId,
            CancellationToken ct = default)
        {
            string path = $"/api/v1/platform/projects/{Uri.EscapeDataString(projectPublicId)}/context";
            return SendSignedJsonAsync<PlatformProjectContextResponse>(HttpMethod.Get, path, null, ct);
        }

        public Task<PlatformApiResult<List<PlatformSyncedReportItem>>> ListSyncedReportsAsync(
            string projectPublicId,
            CancellationToken ct = default)
        {
            string path = $"/api/v1/platform/projects/{Uri.EscapeDataString(projectPublicId)}/reports";
            return SendSignedJsonAsync<List<PlatformSyncedReportItem>>(HttpMethod.Get, path, null, ct);
        }

        public Task<PlatformApiResult<object>> UnlinkDeviceAsync(
            string projectPublicId,
            CancellationToken ct = default)
        {
            string path = $"/api/v1/platform/projects/{Uri.EscapeDataString(projectPublicId)}/pair";
            return SendSignedJsonAsync<object>(HttpMethod.Delete, path, null, ct);
        }

        /// <summary>
        /// Uploads a Daily Offload Report PDF + structured metadata using the frozen hash-of-hashes
        /// Ed25519 multipart signing contract:
        ///   meta_sha256 = SHA256(UTF8(metadata_json))
        ///   pdf_sha256  = SHA256(raw_pdf_bytes)
        ///   X-FR-Body-Sha256 = SHA256(UTF8("{meta_sha256}\n{pdf_sha256}"))
        /// </summary>
        public async Task<PlatformApiResult<PlatformReportUploadResponse>> UploadDailyReportAsync(
            string projectPublicId,
            PlatformReportMetadata metadata,
            string pdfFilePath,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(projectPublicId))
                return Fail<PlatformReportUploadResponse>(400, "missing_project", "Project is not paired with the Web Platform.");

            if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
                return Fail<PlatformReportUploadResponse>(400, "missing_pdf", "Daily PDF file does not exist on disk.");

            var fi = new FileInfo(pdfFilePath);
            if (fi.Length <= 5)
                return Fail<PlatformReportUploadResponse>(400, "empty_pdf", "Daily PDF file is empty.");

            if (fi.Length > MaxPdfSizeBytes)
                return Fail<PlatformReportUploadResponse>(413, "payload_too_large",
                    $"PDF size ({fi.Length / (1024.0 * 1024.0):F1} MiB) exceeds the 25 MiB Platform upload limit.");

            byte[] pdfBytes = await File.ReadAllBytesAsync(pdfFilePath, ct);

            // Validate %PDF- magic bytes before transmitting
            if (pdfBytes.Length < 5 ||
                pdfBytes[0] != 0x25 || pdfBytes[1] != 0x50 || pdfBytes[2] != 0x44 || pdfBytes[3] != 0x46 || pdfBytes[4] != 0x2D)
            {
                return Fail<PlatformReportUploadResponse>(400, "invalid_pdf", "File does not start with valid %PDF- header.");
            }

            string pdfSha = Convert.ToHexString(SHA256.HashData(pdfBytes)).ToLowerInvariant();
            metadata.PdfSha256 = pdfSha;
            if (string.IsNullOrWhiteSpace(metadata.Filename))
                metadata.Filename = Path.GetFileName(pdfFilePath);

            string metadataJson = JsonSerializer.Serialize(metadata, JsonOpts);
            byte[] metaBytes = Encoding.UTF8.GetBytes(metadataJson);
            string metaSha = Convert.ToHexString(SHA256.HashData(metaBytes)).ToLowerInvariant();

            // Frozen hash-of-hashes input for BuildSignedHeaders (which computes SHA256 over this input!)
            byte[] hashOfHashesInput = Encoding.UTF8.GetBytes($"{metaSha}\n{pdfSha}");

            string path = $"/api/v1/platform/projects/{Uri.EscapeDataString(projectPublicId)}/reports";
            var headers = ProjectShareCrypto.BuildSignedHeaders(_identity, "POST", path, hashOfHashesInput);

            using var form = new MultipartFormDataContent();
            var metaContent = new ByteArrayContent(metaBytes);
            metaContent.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            form.Add(metaContent, "metadata");

            var pdfContent = new ByteArrayContent(pdfBytes);
            pdfContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(pdfContent, "pdf", metadata.Filename);

            using var req = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path) { Content = form };
            foreach (var kv in headers)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            try
            {
                using var resp = await _http.SendAsync(req, ct);
                string text = await resp.Content.ReadAsStringAsync(ct);
                int code = (int)resp.StatusCode;
                if (!resp.IsSuccessStatusCode)
                    return ParseError<PlatformReportUploadResponse>(code, text);

                var data = JsonSerializer.Deserialize<PlatformReportUploadResponse>(text, JsonOpts);
                return new PlatformApiResult<PlatformReportUploadResponse> { IsSuccess = true, StatusCode = code, Data = data };
            }
            catch (Exception ex)
            {
                return Fail<PlatformReportUploadResponse>(0, "network_error", ex.Message);
            }
        }

        /// <summary>
        /// Builds the complete PlatformReportMetadata DTO from selected TransferRecords and the exported PDF.
        /// Uses a deterministic UUID per (projectPublicId, shootDate) so wrap re-exports update the Drive file in place.
        /// </summary>
        public static PlatformReportMetadata BuildReportMetadata(
            IReadOnlyList<TransferRecord> records,
            DitProject? project,
            string pdfFilePath,
            string operatorName,
            string appVersion)
        {
            var first = records.FirstOrDefault();
            string shootDate = !string.IsNullOrWhiteSpace(project?.ActiveShootDayDateIso)
                ? project!.ActiveShootDayDateIso
                : (first?.ShootDayDateIso ?? DateTime.Now.ToString("yyyy-MM-dd"));
            int shootDayNum = project?.ShootDayNumber ?? first?.ShootDayNumber ?? 1;
            string projectKey = project?.PlatformLink?.ProjectPublicId ?? project?.ProjectId ?? "global";

            // Deterministic v5-style GUID for (projectPublicId, shootDate) so re-exports overwrite cleanly in place
            byte[] uuidHash = SHA256.HashData(Encoding.UTF8.GetBytes($"fr-report:{projectKey}:{shootDate}"));
            var deterministicUuid = new Guid(uuidHash.AsSpan(0, 16)).ToString("D");

            var allFiles = records.SelectMany(r => r.Files).ToList();
            int filesVerified = records.Sum(r => r.VerifiedFilesCount);
            int filesUnverified = records.Sum(r => r.UnverifiedFilesCount);
            int filesIncomplete = records.Sum(r => r.IncompleteFilesCount);
            int filesMoved = records.Sum(r => r.FilesMoved);
            int filesDeleted = records.Sum(r => r.FilesDeleted);
            int filesSkipped = records.Sum(r => r.FilesSkippedLocked);
            int filesFailed = records.Sum(r => r.FilesFailed);
            int hashRetries = records.Sum(r => r.TotalHashRetries);

            int copiedOrUpdated = records.Sum(r => r.FilesCopied + r.FilesUpdated);
            int denom = Math.Max(copiedOrUpdated, filesVerified + filesUnverified + filesFailed);
            double verifiedPct = denom > 0 ? Math.Round(100.0 * filesVerified / denom, 2) : 100.0;

            var avgSpeeds = records.Where(r => r.AverageSpeedMBps > 0.05).Select(r => r.AverageSpeedMBps).ToList();
            double avgSpeed = avgSpeeds.Count > 0 ? Math.Round(avgSpeeds.Average(), 2) : 0.0;

            var codecs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            double totalRuntime = 0;
            foreach (var f in allFiles)
            {
                if (f.DurationSeconds > 0) totalRuntime += f.DurationSeconds;
                if (!string.IsNullOrWhiteSpace(f.Codec))
                {
                    codecs[f.Codec] = codecs.TryGetValue(f.Codec, out int c) ? c + 1 : 1;
                }
            }

            var rolls = records
                .Where(r => string.Equals(r.JobType, "Offload", StringComparison.OrdinalIgnoreCase))
                .Select(r => r.JobName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var destDrives = records
                .SelectMany(r => r.Locations)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => Path.GetFileName(Path.TrimEndingDirectorySeparator(l.Trim())) is { Length: > 0 } leaf ? leaf : l.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new PlatformReportMetadata
            {
                ReportUuid = deterministicUuid,
                ShootDate = shootDate,
                ShootDayNumber = shootDayNum,
                Filename = Path.GetFileName(pdfFilePath),
                ReplaceExisting = true,
                TotalBytes = records.Sum(r => r.EffectiveTotalBytesTransferred),
                FilesCount = allFiles.Count > 0 ? allFiles.Count : copiedOrUpdated,
                FilesVerified = filesVerified,
                FilesUnverified = filesUnverified,
                FilesIncomplete = filesIncomplete,
                FilesMoved = filesMoved,
                FilesDeleted = filesDeleted,
                FilesSkipped = filesSkipped,
                FilesFailed = filesFailed,
                HashRetries = hashRetries,
                CardsCount = records.Count(r => string.Equals(r.JobType, "Offload", StringComparison.OrdinalIgnoreCase)),
                VerifiedPercent = verifiedPct,
                AverageSpeedMbps = avgSpeed,
                DurationSeconds = Math.Round(records.Sum(r => Math.Max(0, r.DurationSeconds)), 2),
                TotalRuntimeSeconds = Math.Round(totalRuntime, 2),
                HashAlgorithm = first?.VerificationMode ?? "xxHash3-64",
                CameraRolls = rolls,
                DestinationDrives = destDrives,
                Codecs = codecs,
                WarningsCount = filesUnverified + filesSkipped + filesIncomplete,
                ErrorsCount = filesFailed,
                DitOperator = !string.IsNullOrWhiteSpace(project?.DitOperator) ? project!.DitOperator : (operatorName ?? string.Empty),
                AppVersion = string.IsNullOrWhiteSpace(appVersion) ? "1.2.2" : appVersion,
                GeneratedUtc = DateTime.UtcNow.ToString("O")
            };
        }

        /// <summary>
        /// Merges pulled Web Platform context (organization, shoot days, key crew) into a local DitProject
        /// without overwriting local drive/slot mappings or existing local roll counters.
        /// </summary>
        public static int ApplyContextToProject(DitProject project, PlatformProjectContextResponse context)
        {
            if (project == null || context == null) return 0;
            int updatedDays = 0;

            if (context.Project != null)
            {
                if (!string.IsNullOrWhiteSpace(context.Project.OrganizationName))
                    project.ProductionCompany = context.Project.OrganizationName;
                if (project.PlatformLink != null)
                {
                    project.PlatformLink.ProjectTitle = context.Project.Title;
                    project.PlatformLink.OrganizationName = context.Project.OrganizationName;
                    project.PlatformLink.OrganizationLogoUrl = context.Project.OrganizationLogoUrl ?? string.Empty;
                    project.PlatformLink.LastContextSyncUtc = DateTime.UtcNow;
                }
            }

            if (context.ShootDays != null)
            {
                foreach (var sd in context.ShootDays.OrderBy(d => d.DayNumber))
                {
                    if (sd.DayNumber <= 0) continue;
                    if (!string.IsNullOrWhiteSpace(sd.ShootDate))
                        project.SetDateForShootDay(sd.DayNumber, sd.ShootDate);
                    if (!string.IsNullOrWhiteSpace(sd.LocationName))
                        project.ShootDayNames[sd.DayNumber] = sd.LocationName.Trim();
                    updatedDays++;
                }
            }

            if (context.KeyCrew != null && context.KeyCrew.Count > 0)
            {
                string? FindCrew(params string[] keywords) =>
                    context.KeyCrew.FirstOrDefault(c =>
                        !string.IsNullOrWhiteSpace(c.FunctionName) &&
                        keywords.Any(k => c.FunctionName!.Contains(k, StringComparison.OrdinalIgnoreCase)))?.DisplayName;

                string? director = FindCrew("Regie", "Director");
                string? dop = FindCrew("DoP", "Kamera", "Cinematographer");
                string? dit = FindCrew("DIT", "Data Wrangler");

                if (!string.IsNullOrWhiteSpace(director)) project.Director = director;
                if (!string.IsNullOrWhiteSpace(dop)) project.Cinematographer = dop;
                if (!string.IsNullOrWhiteSpace(dit)) project.DitOperator = dit;
            }

            return updatedDays;
        }

        private async Task EnsureDeviceRegisteredAsync(string appVersion, CancellationToken ct)
        {
            var body = new
            {
                device_id = _identity.DeviceId,
                public_key = _identity.PublicKeyBase64Url,
                app_version = string.IsNullOrWhiteSpace(appVersion) ? "1.2.2" : appVersion
            };
            await SendSignedJsonAsync<object>(HttpMethod.Post, "/api/v1/devices/register", body, ct);
        }

        private async Task<PlatformApiResult<T>> SendSignedJsonAsync<T>(
            HttpMethod method,
            string pathAndQuery,
            object? bodyObj,
            CancellationToken ct)
        {
            byte[] rawBody = bodyObj != null
                ? Encoding.UTF8.GetBytes(JsonSerializer.Serialize(bodyObj, JsonOpts))
                : Array.Empty<byte>();

            var headers = ProjectShareCrypto.BuildSignedHeaders(_identity, method.Method, pathAndQuery, rawBody);
            using var req = new HttpRequestMessage(method, _baseUrl + pathAndQuery);
            if (bodyObj != null)
                req.Content = new ByteArrayContent(rawBody) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } } };

            foreach (var kv in headers)
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);

            try
            {
                using var resp = await _http.SendAsync(req, ct);
                string text = await resp.Content.ReadAsStringAsync(ct);
                int code = (int)resp.StatusCode;
                if (!resp.IsSuccessStatusCode)
                    return ParseError<T>(code, text);

                T? data = default;
                if (!string.IsNullOrWhiteSpace(text) && typeof(T) != typeof(object))
                {
                    data = JsonSerializer.Deserialize<T>(text, JsonOpts);
                }
                return new PlatformApiResult<T> { IsSuccess = true, StatusCode = code, Data = data };
            }
            catch (Exception ex)
            {
                return Fail<T>(0, "network_error", ex.Message);
            }
        }

        private static PlatformApiResult<T> ParseError<T>(int statusCode, string responseText)
        {
            try
            {
                using var doc = JsonDocument.Parse(responseText);
                var root = doc.RootElement;
                string err = root.TryGetProperty("error", out var e) ? e.GetString() ?? $"http_{statusCode}" : $"http_{statusCode}";
                string msg = root.TryGetProperty("message", out var m) ? m.GetString() ?? responseText : responseText;
                return Fail<T>(statusCode, err, msg);
            }
            catch
            {
                return Fail<T>(statusCode, $"http_{statusCode}", string.IsNullOrWhiteSpace(responseText) ? $"HTTP {statusCode}" : responseText);
            }
        }

        private static PlatformApiResult<T> Fail<T>(int statusCode, string code, string message) => new()
        {
            IsSuccess = false,
            StatusCode = statusCode,
            ErrorCode = code,
            ErrorMessage = message
        };

        public void Dispose()
        {
            if (_ownsHttp) _http.Dispose();
        }
    }
}
