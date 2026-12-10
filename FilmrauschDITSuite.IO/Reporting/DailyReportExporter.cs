using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using FilmrauschDITSuite.Core.Models;
using FilmrauschDITSuite.IO.Media;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace FilmrauschDITSuite.IO.Reporting
{
    public sealed class DailyReportOptions
    {
        public string ReportTitle { get; set; } = "DAILY DIT TRANSFER REPORT";
        public string ProjectName { get; set; } = "Untitled Production";
        public string ShootDayDisplay { get; set; } = "Day 01";
        public string ShootDateDisplay { get; set; } = DateTime.Now.ToString("dd.MM.yyyy");
        public string ProductionCompany { get; set; } = string.Empty;
        public string Client { get; set; } = string.Empty;
        public string Director { get; set; } = string.Empty;
        public string Cinematographer { get; set; } = string.Empty;
        public string DitOperator { get; set; } = string.Empty;
        public string CustomLogoPath { get; set; } = string.Empty;

        public bool IncludeFileDetails { get; set; } = true;
        public bool IncludeFourFrameStrips { get; set; } = true;
        public int MaxThumbnailsPerReport { get; set; } = 60;
    }

    public sealed class DailyReportExporter
    {
        private static bool _licenseConfigured;
        private readonly MediaProbeService _mediaProbe = new();

        public DailyReportExporter()
        {
            if (!_licenseConfigured)
            {
                QuestPDF.Settings.License = LicenseType.Community;
                _licenseConfigured = true;
            }
        }

        public string ExportDailyPdf(IReadOnlyList<TransferRecord> records, DailyReportOptions options, string outputPdfPath)
        {
            if (records == null || records.Count == 0)
                throw new InvalidOperationException("No transfer records selected for PDF export.");

            string fullOutput = Path.GetFullPath(outputPdfPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);

            string tempStripDir = Path.Combine(Path.GetTempPath(), $"Filmrausch_PdfStrips_{Guid.NewGuid():N}");
            var stripByFileKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                // Pre-extract 4-frame video contact strips & metadata for online video clips (if enabled)
                if (options.IncludeFileDetails && options.IncludeFourFrameStrips && _mediaProbe.IsFfprobeAvailable)
                {
                    int extracted = 0;
                    foreach (var rec in records)
                    {
                        foreach (var f in rec.Files)
                        {
                            if (!f.IsVideoClip || extracted >= options.MaxThumbnailsPerReport) continue;
                            if (f.ActionKind == "Deleted" || f.ActionKind == "SkippedLocked") continue;

                            string? onlinePath = ResolveOnlinePath(f);
                            if (string.IsNullOrEmpty(onlinePath)) continue;

                            if (string.IsNullOrEmpty(f.Dimensions) || f.DurationSeconds <= 0)
                            {
                                var meta = _mediaProbe.ProbeVideoMetadata(onlinePath);
                                if (meta != null)
                                {
                                    f.Framerate = meta.Framerate;
                                    f.TimeCode = meta.TimeCode;
                                    f.Dimensions = meta.Dimensions;
                                    f.Codec = meta.Codec;
                                    f.Duration = meta.Duration;
                                    f.DurationSeconds = meta.DurationSeconds;
                                }
                            }

                            if (_mediaProbe.IsFfmpegAvailable && f.DurationSeconds > 0.1)
                            {
                                string key = $"{rec.RecordId}|{f.RelativePath}";
                                string pngPath = Path.Combine(tempStripDir, $"strip_{extracted:D4}.png");
                                if (_mediaProbe.TryExtractFourFrameStrip(onlinePath, f.DurationSeconds, pngPath))
                                {
                                    stripByFileKey[key] = pngPath;
                                    extracted++;
                                }
                            }
                        }
                    }
                }

                long totalBytes = records.Sum(r => r.TotalBytesTransferred);
                int totalCopied = records.Sum(r => r.FilesCopied + r.FilesUpdated);
                int totalMoved = records.Sum(r => r.FilesMoved);
                int totalDeleted = records.Sum(r => r.FilesDeleted);
                int totalSkipped = records.Sum(r => r.FilesSkippedLocked + r.FilesFailed);
                double avgSpeed = records.Where(r => r.AverageSpeedMBps > 0.05).Select(r => r.AverageSpeedMBps).DefaultIfEmpty(0).Average();

                bool hasLogo = !string.IsNullOrWhiteSpace(options.CustomLogoPath) && File.Exists(options.CustomLogoPath);

                Document.Create(container =>
                {
                    container.Page(page =>
                    {
                        page.Size(PageSizes.A4);
                        page.Margin(28);
                        page.PageColor(Colors.White);
                        page.DefaultTextStyle(x => x.FontSize(9).FontColor("#1F2937"));

                        // --- HEADER ---
                        page.Header().PaddingBottom(10).BorderBottom(1.5f).BorderColor("#111827").Row(row =>
                        {
                            if (hasLogo)
                            {
                                row.ConstantItem(56).PaddingRight(10).AlignMiddle().Image(options.CustomLogoPath).FitArea();
                            }

                            row.RelativeItem().Column(col =>
                            {
                                col.Item().Text(options.ReportTitle).FontSize(8).Bold().FontColor("#B45309").LetterSpacing(0.08f);
                                col.Item().Text(options.ProjectName).FontSize(16).Bold().FontColor("#111827");
                                var metaParts = new List<string>();
                                if (!string.IsNullOrWhiteSpace(options.ProductionCompany)) metaParts.Add($"Production: {options.ProductionCompany}");
                                if (!string.IsNullOrWhiteSpace(options.Client)) metaParts.Add($"Client: {options.Client}");
                                if (!string.IsNullOrWhiteSpace(options.Director)) metaParts.Add($"Regisseur: {options.Director}");
                                if (!string.IsNullOrWhiteSpace(options.Cinematographer)) metaParts.Add($"DoP: {options.Cinematographer}");
                                if (metaParts.Count > 0)
                                {
                                    col.Item().PaddingTop(2).Text(string.Join("  •  ", metaParts)).FontSize(8).FontColor("#4B5563");
                                }
                            });

                            row.ConstantItem(150).AlignRight().Column(col =>
                            {
                                col.Item().AlignRight().Text($"{options.ShootDayDisplay}  •  {options.ShootDateDisplay}").FontSize(11).Bold().FontColor("#047857");
                                if (!string.IsNullOrWhiteSpace(options.DitOperator))
                                    col.Item().AlignRight().Text($"DIT: {options.DitOperator}").FontSize(8.5f).FontColor("#374151");
                                col.Item().AlignRight().Text($"Generated: {DateTime.Now:dd.MM.yyyy HH:mm}").FontSize(7.5f).FontColor("#6B7280");
                            });
                        });

                        // --- CONTENT ---
                        page.Content().PaddingVertical(10).Column(col =>
                        {
                            col.Spacing(12);

                            // 1. KPI Summary Strip
                            col.Item().Background("#F8FAFC").Border(1).BorderColor("#E2E8F0").Padding(10).Row(row =>
                            {
                                void Stat(string label, string value, string color = "#111827")
                                {
                                    row.RelativeItem().Column(c =>
                                    {
                                        c.Item().Text(label).FontSize(7.5f).Bold().FontColor("#64748B");
                                        c.Item().Text(value).FontSize(12).Bold().FontColor(color);
                                    });
                                }

                                Stat("TRANSFERS", records.Count.ToString());
                                Stat("TOTAL DATA", TransferFileRecord.FormatBytes(totalBytes));
                                Stat("FILES VERIFIED", totalCopied.ToString(), "#047857");
                                Stat("MOVED / DELETED", $"{totalMoved} / {totalDeleted}");
                                Stat("AVG SPEED", avgSpeed > 0.05 ? $"{avgSpeed:F1} MB/s" : "—");
                                if (totalSkipped > 0)
                                    Stat("WARNINGS / LOCKED", totalSkipped.ToString(), "#B45309");
                            });

                            // 2. Transfer Runs Overview Table
                            col.Item().Text("TRANSFER RUNS SUMMARY").FontSize(10).Bold().FontColor("#111827");
                            col.Item().Table(table =>
                            {
                                table.ColumnsDefinition(cols =>
                                {
                                    cols.ConstantColumn(85);
                                    cols.RelativeColumn(2.2f);
                                    cols.ConstantColumn(65);
                                    cols.ConstantColumn(65);
                                    cols.ConstantColumn(65);
                                    cols.RelativeColumn(1.8f);
                                });

                                table.Header(header =>
                                {
                                    void H(string txt) => header.Cell().Background("#111827").Padding(5).Text(txt).FontSize(8).Bold().FontColor(Colors.White);
                                    H("Time");
                                    H("Job / Profile");
                                    H("Status");
                                    H("Data");
                                    H("Speed");
                                    H("Summary");
                                });

                                bool alt = false;
                                foreach (var rec in records)
                                {
                                    string bg = alt ? "#F9FAFB" : "#FFFFFF";
                                    alt = !alt;
                                    string statusCol = rec.Status == "Completed" ? "#047857" : rec.Status == "Partial" ? "#B45309" : "#DC2626";

                                    table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#E5E7EB").Padding(5).Text(rec.StartedUtc.ToLocalTime().ToString("HH:mm:ss")).FontSize(8);
                                    table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#E5E7EB").Padding(5).Text(rec.JobName).FontSize(8).SemiBold();
                                    table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#E5E7EB").Padding(5).Text(rec.Status).FontSize(8).Bold().FontColor(statusCol);
                                    table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#E5E7EB").Padding(5).Text(rec.TotalSizeDisplay).FontSize(8);
                                    table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#E5E7EB").Padding(5).Text(rec.SpeedDisplay).FontSize(8);
                                    table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#E5E7EB").Padding(5).Text(rec.SummaryCountsText).FontSize(7.5f).FontColor("#4B5563");
                                }
                            });

                            // 3. Detailed Clip & File Contact Sheet (ShotPut Pro Style!)
                            if (options.IncludeFileDetails)
                            {
                                foreach (var rec in records)
                                {
                                    if (rec.Files.Count == 0) continue;

                                    col.Item().PaddingTop(6).BorderBottom(1).BorderColor("#CBD5E1").PaddingBottom(3).Row(r =>
                                    {
                                        r.RelativeItem().Text($"{rec.JobName}  —  {rec.TimeRangeDisplay}").FontSize(10).Bold().FontColor("#111827");
                                        r.ConstantItem(130).AlignRight().Text($"{rec.Files.Count} item(s) • {rec.TotalSizeDisplay}").FontSize(8.5f).FontColor("#475569");
                                    });

                                    foreach (var f in rec.Files)
                                    {
                                        string stripKey = $"{rec.RecordId}|{f.RelativePath}";
                                        stripByFileKey.TryGetValue(stripKey, out string? stripPath);

                                        col.Item().ShowEntire().PaddingBottom(8).BorderBottom(0.5f).BorderColor("#E2E8F0").Column(clipCol =>
                                        {
                                            clipCol.Spacing(4);

                                            // Clip Title Line: "0007U4.MXF   163.0 MB"
                                            clipCol.Item().Row(r =>
                                            {
                                                r.RelativeItem().Text(t =>
                                                {
                                                    t.Span(f.FileName).Bold().FontSize(10).FontColor("#111827");
                                                    t.Span($"  {f.FormattedSize}").FontSize(9.5f).FontColor("#6B7280");
                                                });
                                                string actionColor = f.ActionKind switch
                                                {
                                                    "Deleted" => "#DC2626",
                                                    "SkippedLocked" or "Failed" => "#B45309",
                                                    "Moved" => "#2563EB",
                                                    _ => "#047857"
                                                };
                                                r.ConstantItem(120).AlignRight().Text(f.ActionKind.ToUpperInvariant()).FontSize(7.5f).Bold().FontColor(actionColor);
                                            });

                                            // Edge-to-Edge 4-Frame Filmstrip (when extracted)
                                            if (!string.IsNullOrEmpty(stripPath) && File.Exists(stripPath))
                                            {
                                                clipCol.Item().Height(82).Image(stripPath).FitWidth();
                                            }

                                            // 2-Column Metadata & Verification Details (ShotPut Pro layout)
                                            clipCol.Item().Row(metaRow =>
                                            {
                                                metaRow.Spacing(14);

                                                // Left Column: Video / File Metadata
                                                metaRow.ConstantItem(155).Column(left =>
                                                {
                                                    left.Spacing(1.5f);
                                                    void Field(string k, string v)
                                                    {
                                                        if (string.IsNullOrWhiteSpace(v)) return;
                                                        left.Item().Text(t =>
                                                        {
                                                            t.Span($"{k}: ").Bold().FontSize(7.5f).FontColor("#374151");
                                                            t.Span(v).FontSize(7.5f).FontColor("#4B5563");
                                                        });
                                                    }

                                                    if (!string.IsNullOrWhiteSpace(f.Dimensions) || !string.IsNullOrWhiteSpace(f.Codec))
                                                    {
                                                        Field("Framerate", f.Framerate);
                                                        Field("TimeCode", f.TimeCode);
                                                        Field("Format", "Video");
                                                        Field("Dimensions", f.Dimensions);
                                                        Field("Codec", f.Codec);
                                                        Field("Duration", f.Duration);
                                                    }
                                                    else
                                                    {
                                                        Field("Relative Path", f.RelativePath);
                                                        Field("Size", f.FormattedSize);
                                                    }
                                                });

                                                // Right Column: Hash, Destinations, Verification Status
                                                metaRow.RelativeItem().Column(right =>
                                                {
                                                    right.Spacing(1.5f);
                                                    if (!string.IsNullOrWhiteSpace(f.HashValue))
                                                    {
                                                        right.Item().Text(t =>
                                                        {
                                                            t.Span($"{FormatHashLabel(f.HashAlgorithm)}: ").Bold().FontSize(7.5f).FontColor("#111827");
                                                            t.Span(f.HashValue).FontSize(7.5f).FontColor("#374151");
                                                        });
                                                    }

                                                    for (int d = 0; d < f.DestinationPaths.Count; d++)
                                                    {
                                                        int idx = d + 1;
                                                        string destPath = f.DestinationPaths[d];
                                                        right.Item().Text(t =>
                                                        {
                                                            t.Span($"Destination {idx}: ").Bold().FontSize(7.5f).FontColor("#374151");
                                                            t.Span(destPath).FontSize(7.5f).FontColor("#4B5563");
                                                        });
                                                    }

                                                    right.Item().Text(t =>
                                                    {
                                                        t.Span("Status: ").Bold().FontSize(7.5f).FontColor("#374151");
                                                        t.Span(string.IsNullOrWhiteSpace(f.HashValue) ? f.Status : $"{f.Status} • {f.HashValue}").FontSize(7.5f).FontColor("#047857");
                                                    });

                                                    if (!string.IsNullOrWhiteSpace(f.ErrorDetail))
                                                    {
                                                        right.Item().Text($"Note: {f.ErrorDetail}").FontSize(7.5f).FontColor("#B45309");
                                                    }
                                                });
                                            });
                                        });
                                    }
                                }
                            }
                        });

                        // --- FOOTER ---
                        page.Footer().BorderTop(0.5f).BorderColor("#CBD5E1").PaddingTop(5).Row(row =>
                        {
                            row.RelativeItem().Text("Filmrausch DIT Suite v6.0 — ASC-MHL v2.0 Verified Transfer Logbook").FontSize(7.5f).FontColor("#6B7280");
                            row.ConstantItem(90).AlignRight().Text(t =>
                            {
                                t.Span("Page ").FontSize(7.5f).FontColor("#6B7280");
                                t.CurrentPageNumber().FontSize(7.5f).Bold().FontColor("#374151");
                                t.Span(" / ").FontSize(7.5f).FontColor("#6B7280");
                                t.TotalPages().FontSize(7.5f).Bold().FontColor("#374151");
                            });
                        });
                    });
                }).GeneratePdf(fullOutput);

                return fullOutput;
            }
            finally
            {
                try { if (Directory.Exists(tempStripDir)) Directory.Delete(tempStripDir, recursive: true); } catch { }
            }
        }

        public string ExportCsv(IReadOnlyList<TransferRecord> records, string outputCsvPath)
        {
            if (records == null || records.Count == 0)
                throw new InvalidOperationException("No transfer records selected for CSV export.");

            string fullOutput = Path.GetFullPath(outputCsvPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);

            var sb = new StringBuilder();
            sb.AppendLine("Project,ShootDay,ShootDate,TransferStartLocal,JobName,JobType,RunStatus,FileName,RelativePath,Action,SizeBytes,HashAlgorithm,HashValue,FileStatus,Framerate,TimeCode,Dimensions,Codec,Duration,Destinations");

            foreach (var rec in records)
            {
                string startLocal = rec.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                if (rec.Files.Count == 0)
                {
                    sb.AppendLine(string.Join(",",
                        Csv(rec.ProjectName), Csv(rec.ShootDayLabel), Csv(rec.DateDisplay), Csv(startLocal),
                        Csv(rec.JobName), Csv(rec.JobType), Csv(rec.Status),
                        Csv(""), Csv(""), Csv("NoChanges"), "0", Csv(rec.VerificationMode), Csv(""), Csv("In Sync"),
                        Csv(""), Csv(""), Csv(""), Csv(""), Csv(""), Csv(string.Join(" | ", rec.Locations))));
                    continue;
                }

                foreach (var f in rec.Files)
                {
                    sb.AppendLine(string.Join(",",
                        Csv(rec.ProjectName), Csv(rec.ShootDayLabel), Csv(rec.DateDisplay), Csv(startLocal),
                        Csv(rec.JobName), Csv(rec.JobType), Csv(rec.Status),
                        Csv(f.FileName), Csv(f.RelativePath), Csv(f.ActionKind), f.SizeBytes.ToString(CultureInfo.InvariantCulture),
                        Csv(f.HashAlgorithm), Csv(f.HashValue), Csv(f.Status),
                        Csv(f.Framerate), Csv(f.TimeCode), Csv(f.Dimensions), Csv(f.Codec), Csv(f.Duration),
                        Csv(string.Join(" | ", f.DestinationPaths))));
                }
            }

            File.WriteAllText(fullOutput, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return fullOutput;
        }

        private static string? ResolveOnlinePath(TransferFileRecord f)
        {
            if (!string.IsNullOrWhiteSpace(f.SourcePath) && File.Exists(f.SourcePath))
                return f.SourcePath;
            foreach (var dest in f.DestinationPaths)
            {
                if (!string.IsNullOrWhiteSpace(dest) && File.Exists(dest))
                    return dest;
            }
            return null;
        }

        private static string FormatHashLabel(string algo) => algo.ToLowerInvariant() switch
        {
            "xxh64" => "XXHash-64",
            "xxh3" => "XXHash3-64",
            "xxh128" => "XXHash3-128",
            "sha1" => "SHA-1",
            "sha256" => "SHA-256",
            "md5" => "MD5",
            _ => string.IsNullOrWhiteSpace(algo) ? "Checksum" : algo.ToUpperInvariant()
        };

        private static string Csv(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
