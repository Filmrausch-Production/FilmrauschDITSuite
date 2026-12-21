using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace FilmrauschDITSuite.Core.Models
{
    /// <summary>
    /// Persisted on DitProject when paired with a Web Production Platform project
    /// at https://dit.filmrausch-production.com (Mode 2: Platform-Linked Sync, opt-in).
    /// Never included in E2EE /api/v1/shares deltas.
    /// </summary>
    public class ProjectPlatformLinkState
    {
        public bool IsPaired { get; set; }
        public string ServerBaseUrl { get; set; } = "https://dit.filmrausch-production.com";
        public string OrganizationPublicId { get; set; } = string.Empty;
        public string OrganizationName { get; set; } = string.Empty;
        public string OrganizationLogoUrl { get; set; } = string.Empty;
        public string ProjectPublicId { get; set; } = string.Empty;
        public string ProjectTitle { get; set; } = string.Empty;
        public bool DriveConnected { get; set; }
        public bool AutoUploadDailyReports { get; set; } = true;
        public DateTime? LinkedUtc { get; set; }
        public DateTime? LastContextSyncUtc { get; set; }
        public DateTime? LastReportUploadUtc { get; set; }
    }

    public sealed class PlatformPairRequest
    {
        [JsonPropertyName("pairing_code")] public string PairingCode { get; set; } = string.Empty;
        [JsonPropertyName("desktop_project_id")] public string DesktopProjectId { get; set; } = string.Empty;
        [JsonPropertyName("desktop_project_name")] public string DesktopProjectName { get; set; } = string.Empty;
        [JsonPropertyName("app_version")] public string AppVersion { get; set; } = "1.2.2";
    }

    public sealed class PlatformPairResponse
    {
        [JsonPropertyName("organization_public_id")] public string OrganizationPublicId { get; set; } = string.Empty;
        [JsonPropertyName("organization_name")] public string OrganizationName { get; set; } = string.Empty;
        [JsonPropertyName("project_public_id")] public string ProjectPublicId { get; set; } = string.Empty;
        [JsonPropertyName("project_title")] public string ProjectTitle { get; set; } = string.Empty;
        [JsonPropertyName("drive_connected")] public bool DriveConnected { get; set; }
        [JsonPropertyName("linked_utc")] public string LinkedUtc { get; set; } = string.Empty;
    }

    public sealed class PlatformProjectContextResponse
    {
        [JsonPropertyName("project")] public PlatformProjectInfo? Project { get; set; }
        [JsonPropertyName("shoot_days")] public List<PlatformShootDayInfo> ShootDays { get; set; } = new();
        [JsonPropertyName("key_crew")] public List<PlatformCrewMember> KeyCrew { get; set; } = new();
        [JsonPropertyName("updated_utc")] public string UpdatedUtc { get; set; } = string.Empty;
    }

    public sealed class PlatformProjectInfo
    {
        [JsonPropertyName("public_id")] public string PublicId { get; set; } = string.Empty;
        [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
        [JsonPropertyName("project_type")] public string ProjectType { get; set; } = string.Empty;
        [JsonPropertyName("phase")] public string Phase { get; set; } = string.Empty;
        [JsonPropertyName("start_date")] public string StartDate { get; set; } = string.Empty;
        [JsonPropertyName("end_date")] public string EndDate { get; set; } = string.Empty;
        [JsonPropertyName("organization_name")] public string OrganizationName { get; set; } = string.Empty;
        [JsonPropertyName("organization_logo_url")] public string? OrganizationLogoUrl { get; set; }
    }

    public sealed class PlatformShootDayInfo
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("day_number")] public int DayNumber { get; set; }
        [JsonPropertyName("shoot_date")] public string ShootDate { get; set; } = string.Empty;
        [JsonPropertyName("call_time")] public string? CallTime { get; set; }
        [JsonPropertyName("location_name")] public string? LocationName { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
    }

    public sealed class PlatformCrewMember
    {
        [JsonPropertyName("display_name")] public string DisplayName { get; set; } = string.Empty;
        [JsonPropertyName("department")] public string? Department { get; set; }
        [JsonPropertyName("function_name")] public string? FunctionName { get; set; }
    }

    public sealed class PlatformReportMetadata
    {
        [JsonPropertyName("report_uuid")] public string ReportUuid { get; set; } = string.Empty;
        [JsonPropertyName("shoot_date")] public string ShootDate { get; set; } = string.Empty;
        [JsonPropertyName("shoot_day_number")] public int ShootDayNumber { get; set; } = 1;
        [JsonPropertyName("filename")] public string Filename { get; set; } = string.Empty;
        [JsonPropertyName("pdf_sha256")] public string PdfSha256 { get; set; } = string.Empty;
        [JsonPropertyName("replace_existing")] public bool ReplaceExisting { get; set; } = true;
        [JsonPropertyName("total_bytes")] public long TotalBytes { get; set; }
        [JsonPropertyName("files_count")] public int FilesCount { get; set; }
        [JsonPropertyName("files_verified")] public int FilesVerified { get; set; }
        [JsonPropertyName("files_unverified")] public int FilesUnverified { get; set; }
        [JsonPropertyName("files_incomplete")] public int FilesIncomplete { get; set; }
        [JsonPropertyName("files_moved")] public int FilesMoved { get; set; }
        [JsonPropertyName("files_deleted")] public int FilesDeleted { get; set; }
        [JsonPropertyName("files_skipped")] public int FilesSkipped { get; set; }
        [JsonPropertyName("files_failed")] public int FilesFailed { get; set; }
        [JsonPropertyName("hash_retries")] public int HashRetries { get; set; }
        [JsonPropertyName("cards_count")] public int CardsCount { get; set; }
        [JsonPropertyName("verified_percent")] public double VerifiedPercent { get; set; }
        [JsonPropertyName("average_speed_mbps")] public double AverageSpeedMbps { get; set; }
        [JsonPropertyName("duration_seconds")] public double DurationSeconds { get; set; }
        [JsonPropertyName("total_runtime_seconds")] public double TotalRuntimeSeconds { get; set; }
        [JsonPropertyName("hash_algorithm")] public string HashAlgorithm { get; set; } = "xxHash3-64";
        [JsonPropertyName("camera_rolls")] public List<string> CameraRolls { get; set; } = new();
        [JsonPropertyName("destination_drives")] public List<string> DestinationDrives { get; set; } = new();
        [JsonPropertyName("codecs")] public Dictionary<string, int> Codecs { get; set; } = new();
        [JsonPropertyName("warnings_count")] public int WarningsCount { get; set; }
        [JsonPropertyName("errors_count")] public int ErrorsCount { get; set; }
        [JsonPropertyName("dit_operator")] public string DitOperator { get; set; } = string.Empty;
        [JsonPropertyName("app_version")] public string AppVersion { get; set; } = "1.2.2";
        [JsonPropertyName("generated_utc")] public string GeneratedUtc { get; set; } = DateTime.UtcNow.ToString("O");
    }

    public sealed class PlatformReportUploadResponse
    {
        [JsonPropertyName("report_id")] public string ReportId { get; set; } = string.Empty;
        [JsonPropertyName("report_uuid")] public string ReportUuid { get; set; } = string.Empty;
        [JsonPropertyName("shoot_day_id")] public long? ShootDayId { get; set; }
        [JsonPropertyName("drive_status")] public string DriveStatus { get; set; } = string.Empty;
        [JsonPropertyName("drive_file_id")] public string? DriveFileId { get; set; }
        [JsonPropertyName("drive_web_view_link")] public string? DriveWebViewLink { get; set; }
        [JsonPropertyName("stored_utc")] public string StoredUtc { get; set; } = string.Empty;
    }

    public sealed class PlatformSyncedReportItem
    {
        [JsonPropertyName("report_id")] public string ReportId { get; set; } = string.Empty;
        [JsonPropertyName("report_uuid")] public string ReportUuid { get; set; } = string.Empty;
        [JsonPropertyName("shoot_date")] public string ShootDate { get; set; } = string.Empty;
        [JsonPropertyName("pdf_sha256")] public string PdfSha256 { get; set; } = string.Empty;
        [JsonPropertyName("drive_status")] public string DriveStatus { get; set; } = string.Empty;
        [JsonPropertyName("drive_web_view_link")] public string? DriveWebViewLink { get; set; }
        [JsonPropertyName("stored_utc")] public string StoredUtc { get; set; } = string.Empty;
    }
}
