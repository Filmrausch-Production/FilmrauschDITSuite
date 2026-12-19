using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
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
        private readonly MediaCacheService _mediaCache = new();

        public DailyReportExporter()
        {
            if (!_licenseConfigured)
            {
                QuestPDF.Settings.License = LicenseType.Community;
                QuestPDF.Settings.UseSystemFonts = true;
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
                // Parallel + Local NVMe MediaCache extraction for 4-frame video contact strips & metadata
                if (options.IncludeFileDetails && options.IncludeFourFrameStrips &&
                    (_mediaProbe.IsFfprobeAvailable || _mediaProbe.IsFfmpegAvailable))
                {
                    var workItems = new List<(string Key, TransferFileRecord File, string OnlinePath)>();
                    foreach (var rec in records)
                    {
                        foreach (var f in rec.Files)
                        {
                            if (!f.IsVideoClip || workItems.Count >= options.MaxThumbnailsPerReport) continue;
                            if (f.ActionKind == "Deleted" || f.ActionKind == "SkippedLocked") continue;

                            string? onlinePath = ResolveOnlinePath(f);
                            if (string.IsNullOrEmpty(onlinePath)) continue;

                            workItems.Add(($"{rec.RecordId}|{f.RelativePath}", f, onlinePath));
                        }
                    }

                    var parallelMap = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
                    Parallel.ForEach(workItems, new ParallelOptions { MaxDegreeOfParallelism = 4 }, item =>
                    {
                        var f = item.File;
                        if (string.IsNullOrEmpty(f.Dimensions) || f.DurationSeconds <= 0)
                        {
                            var meta = _mediaCache.GetOrProbeMetadata(item.OnlinePath, f.HashValue, _mediaProbe);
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

                        if (_mediaProbe.IsFfmpegAvailable)
                        {
                            string? cachedPng = _mediaCache.GetOrCreateFourFrameStrip(item.OnlinePath, f.HashValue, f.DurationSeconds, _mediaProbe);
                            if (!string.IsNullOrEmpty(cachedPng))
                            {
                                parallelMap[item.Key] = cachedPng;
                            }
                        }
                    });

                    foreach (var kv in parallelMap)
                    {
                        stripByFileKey[kv.Key] = kv.Value;
                    }
                }

                long totalBytes = records.Sum(r => r.TotalBytesTransferred);
                int totalCopied = records.Sum(r => r.FilesCopied + r.FilesUpdated);
                int totalMoved = records.Sum(r => r.FilesMoved);
                int totalDeleted = records.Sum(r => r.FilesDeleted);
                int totalSkipped = records.Sum(r => r.FilesSkippedLocked + r.FilesFailed);
                double avgSpeed = records.Where(r => r.AverageSpeedMBps > 0.05).Select(r => r.AverageSpeedMBps).DefaultIfEmpty(0).Average();

                string? resolvedLogoPath = ResolveBrandLogoPath(options.CustomLogoPath);
                bool hasLogo = !string.IsNullOrEmpty(resolvedLogoPath);

                // Filmrausch Light Editorial Palette (print-friendly, crisp cinema elegance)
                const string inkPrimary = "#0B1118";     // Deep Filmrausch navy-charcoal
                const string inkSecondary = "#334155";   // Slate body
                const string inkMuted = "#64748B";       // Muted caption
                const string goldAccent = "#B8934A";     // Print-legible brushed Filmrausch gold
                const string goldHairline = "#DFCA9B";   // Signature Filmrausch gold rule
                const string ivorySurface = "#FAF8F3";   // Warm alabaster card fill
                const string borderLight = "#E5E0D5";    // Subtle warm border
                const string verifiedGreen = "#0F766E";  // Refined cinema emerald

                Document.Create(container =>
                {
                    container.Page(page =>
                    {
                        page.Size(PageSizes.A4);
                        page.Margin(28);
                        page.PageColor(Colors.White);
                        page.DefaultTextStyle(x => x.FontSize(9).FontColor(inkPrimary));

                        // --- FILMRAUSCH EDITORIAL HEADER ---
                        page.Header().PaddingBottom(12).Column(headerCol =>
                        {
                            // Signature thin top gold bar
                            headerCol.Item().Height(3).Background(goldHairline);

                            headerCol.Item().PaddingTop(10).Row(row =>
                            {
                                if (hasLogo)
                                {
                                    try
                                    {
                                        bool isSvg = resolvedLogoPath!.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
                                        byte[] logoBytes = File.ReadAllBytes(resolvedLogoPath!);
                                        if (logoBytes.Length > 0)
                                        {
                                            var logoSlot = row.ConstantItem(isSvg ? 132 : 64).MaxHeight(46).PaddingRight(12).AlignMiddle();
                                            if (isSvg)
                                                logoSlot.Svg(Encoding.UTF8.GetString(logoBytes)).FitArea();
                                            else
                                                logoSlot.Image(logoBytes).FitArea();
                                        }
                                    }
                                    catch { }
                                }

                                row.RelativeItem().Column(col =>
                                {
                                    col.Item().Row(brandRow =>
                                    {
                                        brandRow.AutoItem().Text("FILMRAUSCH").FontSize(8.5f).Bold().FontColor(goldAccent).LetterSpacing(0.18f);
                                        brandRow.AutoItem().PaddingLeft(6).Text($"•  {options.ReportTitle}").FontSize(8).SemiBold().FontColor(inkMuted).LetterSpacing(0.08f);
                                    });
                                    col.Item().PaddingTop(2).Text(options.ProjectName).FontSize(18).Bold().FontColor(inkPrimary);
                                });

                                row.ConstantItem(165).AlignRight().AlignMiddle().Column(col =>
                                {
                                    col.Item().AlignRight().Background(ivorySurface).Border(1).BorderColor(goldHairline).PaddingVertical(4).PaddingHorizontal(10).Text($"{options.ShootDayDisplay.ToUpperInvariant()}  •  {options.ShootDateDisplay}")
                                        .FontSize(10).Bold().FontColor(inkPrimary);
                                    col.Item().PaddingTop(3).AlignRight().Text($"Generated {DateTime.Now:dd.MM.yyyy  HH:mm}").FontSize(7.5f).FontColor(inkMuted);
                                });
                            });

                            // Clean Production Credits Strip (Production, Client, Regisseur, DoP, DIT)
                            var credits = new List<(string Label, string Value)>();
                            if (!string.IsNullOrWhiteSpace(options.ProductionCompany)) credits.Add(("PRODUCTION", options.ProductionCompany));
                            if (!string.IsNullOrWhiteSpace(options.Client)) credits.Add(("CLIENT", options.Client));
                            if (!string.IsNullOrWhiteSpace(options.Director)) credits.Add(("REGISSEUR", options.Director));
                            if (!string.IsNullOrWhiteSpace(options.Cinematographer)) credits.Add(("DoP", options.Cinematographer));
                            if (!string.IsNullOrWhiteSpace(options.DitOperator)) credits.Add(("DIT", options.DitOperator));

                            if (credits.Count > 0)
                            {
                                headerCol.Item().PaddingTop(8).BorderTop(0.5f).BorderBottom(1).BorderColor(borderLight).PaddingVertical(5).Row(credRow =>
                                {
                                    credRow.Spacing(14);
                                    foreach (var (lbl, val) in credits)
                                    {
                                        credRow.AutoItem().Text(t =>
                                        {
                                            t.Span($"{lbl}  ").FontSize(7).Bold().FontColor(goldAccent).LetterSpacing(0.08f);
                                            t.Span(val).FontSize(8).SemiBold().FontColor(inkSecondary);
                                        });
                                    }
                                });
                            }
                            else
                            {
                                headerCol.Item().PaddingTop(8).Height(1).Background(borderLight);
                            }
                        });

                        // --- CONTENT ---
                        page.Content().PaddingVertical(10).Column(col =>
                        {
                            col.Spacing(14);

                            // 1. Warm Ivory KPI Summary Strip with Gold Top Accent
                            col.Item().Background(ivorySurface).Border(1).BorderColor(borderLight).Padding(11).Row(row =>
                            {
                                void Stat(string label, string value, string color = inkPrimary)
                                {
                                    row.RelativeItem().Column(c =>
                                    {
                                        c.Item().Text(label).FontSize(7).Bold().FontColor(goldAccent).LetterSpacing(0.1f);
                                        c.Item().PaddingTop(2).Text(value).FontSize(13).Bold().FontColor(color);
                                    });
                                }

                                Stat("TRANSFERS", records.Count.ToString());
                                Stat("TOTAL DATA", TransferFileRecord.FormatBytes(totalBytes));
                                Stat("VERIFIED FILES", totalCopied.ToString(), verifiedGreen);
                                Stat("MOVED / DELETED", $"{totalMoved} / {totalDeleted}");
                                Stat("AVG SPEED", avgSpeed > 0.05 ? $"{avgSpeed:F1} MB/s" : "—");
                                if (totalSkipped > 0)
                                    Stat("LOCKED / WARN", totalSkipped.ToString(), "#B45309");
                            });

                            // 2. Transfer Runs Overview Table
                            col.Item().Column(sec =>
                            {
                                sec.Spacing(5);
                                sec.Item().Text("TRANSFER RUNS SUMMARY").FontSize(8.5f).Bold().FontColor(goldAccent).LetterSpacing(0.12f);
                                sec.Item().Table(table =>
                                {
                                    table.ColumnsDefinition(cols =>
                                    {
                                        cols.ConstantColumn(48);
                                        cols.RelativeColumn(3.2f);
                                        cols.ConstantColumn(56);
                                        cols.ConstantColumn(48);
                                        cols.ConstantColumn(58);
                                        cols.RelativeColumn(1.4f);
                                    });

                                    table.Header(header =>
                                    {
                                        void H(string txt) => header.Cell().Background(inkPrimary).BorderBottom(2).BorderColor(goldHairline).PaddingVertical(6).PaddingHorizontal(5).Text(txt).FontSize(7.5f).Bold().FontColor(goldHairline).LetterSpacing(0.06f);
                                        H("TIME");
                                        H("JOB / PROFILE");
                                        H("STATUS");
                                        H("DATA");
                                        H("SPEED");
                                        H("SUMMARY");
                                    });

                                    bool alt = false;
                                    foreach (var rec in records)
                                    {
                                        string bg = alt ? ivorySurface : "#FFFFFF";
                                        alt = !alt;
                                        string statusCol = rec.Status == "Completed" ? verifiedGreen : rec.Status == "Partial" ? "#B45309" : "#DC2626";

                                        table.Cell().Background(bg).BorderBottom(0.5f).BorderColor(borderLight).Padding(5).Text(rec.StartedUtc.ToLocalTime().ToString("HH:mm:ss")).FontSize(8).FontColor(inkSecondary);
                                        table.Cell().Background(bg).BorderBottom(0.5f).BorderColor(borderLight).Padding(5).Text(rec.JobName).FontSize(8).Bold().FontColor(inkPrimary);
                                        table.Cell().Background(bg).BorderBottom(0.5f).BorderColor(borderLight).Padding(5).Text(rec.Status).FontSize(8).Bold().FontColor(statusCol);
                                        table.Cell().Background(bg).BorderBottom(0.5f).BorderColor(borderLight).Padding(5).Text(rec.TotalSizeDisplay).FontSize(8).SemiBold();
                                        table.Cell().Background(bg).BorderBottom(0.5f).BorderColor(borderLight).Padding(5).Text(rec.SpeedDisplay).FontSize(8).FontColor(inkSecondary);
                                        table.Cell().Background(bg).BorderBottom(0.5f).BorderColor(borderLight).Padding(5).Text(rec.SummaryCountsText).FontSize(7.5f).FontColor(inkMuted);
                                    }
                                });
                            });

                            // 3. Detailed Clip & File Contact Sheet (Filmrausch Light Editorial + ShotPut Pro Layout)
                            if (options.IncludeFileDetails)
                            {
                                foreach (var rec in records)
                                {
                                    if (rec.Files.Count == 0) continue;

                                    col.Item().PaddingTop(6).BorderBottom(1.2f).BorderColor(goldHairline).PaddingBottom(4).Row(r =>
                                    {
                                        r.RelativeItem().Text(t =>
                                        {
                                            t.Span(rec.JobName).FontSize(10.5f).Bold().FontColor(inkPrimary);
                                            t.Span($"   •   {rec.TimeRangeDisplay}").FontSize(8.5f).FontColor(inkMuted);
                                        });
                                        r.ConstantItem(135).AlignRight().Text($"{rec.Files.Count} item(s)  •  {rec.TotalSizeDisplay}").FontSize(8.5f).SemiBold().FontColor(inkSecondary);
                                    });

                                    foreach (var f in rec.Files)
                                    {
                                        string stripKey = $"{rec.RecordId}|{f.RelativePath}";
                                        stripByFileKey.TryGetValue(stripKey, out string? stripPath);
                                        bool isAudioFile = IsAudioExtension(Path.GetExtension(f.FileName));
                                        bool isVideoCard = !isAudioFile && (f.IsVideoClip || (!string.IsNullOrEmpty(stripPath) && File.Exists(stripPath)) || !string.IsNullOrWhiteSpace(f.Dimensions));

                                        string actionColor = f.ActionKind switch
                                        {
                                            "Deleted" or "Mismatch" or "Missing" or "Error" => "#DC2626",
                                            "SkippedLocked" or "Failed" => "#B45309",
                                            "Moved" => "#1D4ED8",
                                            _ => verifiedGreen
                                        };

                                        if (isAudioFile)
                                        {
                                            // COMPACT AUDIO LEDGER ROW (~3-4x more compact than video cards!)
                                            col.Item().ShowEntire().BorderLeft(1.8f).BorderColor("#94A3B8").PaddingLeft(7).PaddingVertical(3).BorderBottom(0.4f).BorderColor(borderLight).Column(audioCol =>
                                            {
                                                audioCol.Spacing(1.5f);
                                                audioCol.Item().Row(r =>
                                                {
                                                    r.RelativeItem().Text(t =>
                                                    {
                                                        t.Span("AUDIO  ").FontSize(6.5f).Bold().FontColor(goldAccent).LetterSpacing(0.06f);
                                                        t.Span(f.FileName).Bold().FontSize(8.2f).FontColor(inkPrimary);
                                                        t.Span($"  ({f.FormattedSize})").FontSize(7.5f).FontColor(inkMuted);
                                                        if (!string.IsNullOrWhiteSpace(f.HashValue))
                                                        {
                                                            t.Span($"   •   {FormatHashLabel(f.HashAlgorithm)}: ").FontSize(7).Bold().FontColor(inkSecondary);
                                                            t.Span(f.HashValue).FontSize(7).FontColor(inkMuted);
                                                        }
                                                    });
                                                    r.ConstantItem(72).AlignRight().Text(f.ActionKind.ToUpperInvariant()).FontSize(6.8f).Bold().FontColor(actionColor).LetterSpacing(0.05f);
                                                });

                                                audioCol.Item().Text(t =>
                                                {
                                                    t.Span(f.RelativePath).FontSize(6.8f).FontColor(inkMuted);
                                                    if (f.DestinationPaths.Count > 0)
                                                    {
                                                        t.Span($"   |   {string.Join("  ;  ", f.DestinationPaths)}").FontSize(6.8f).FontColor(inkSecondary);
                                                    }
                                                    t.Span($"   •   {f.Status}").FontSize(6.8f).SemiBold().FontColor(verifiedGreen);
                                                    if (!string.IsNullOrWhiteSpace(f.ErrorDetail))
                                                    {
                                                        t.Span($"   •   Note: {f.ErrorDetail}").FontSize(6.8f).FontColor("#B45309");
                                                    }
                                                });
                                            });
                                            continue;
                                        }

                                        // VIDEO HERO CARD (larger 104pt 4-frame contact strip) & STANDARD NON-AUDIO FILE CARD
                                        float padBottom = isVideoCard ? 11f : 7f;
                                        float titleFont = isVideoCard ? 10.5f : 9.2f;
                                        float metaFont = isVideoCard ? 8f : 7.3f;

                                        col.Item().ShowEntire().BorderLeft(2.5f).BorderColor(goldHairline).PaddingLeft(9).PaddingBottom(padBottom).BorderBottom(0.5f).BorderColor(borderLight).Column(clipCol =>
                                        {
                                            clipCol.Spacing(isVideoCard ? 5 : 3.5f);

                                            // Clip Title Line: "0007U4.MXF   163.0 MB"
                                            clipCol.Item().Row(r =>
                                            {
                                                r.RelativeItem().Text(t =>
                                                {
                                                    t.Span(f.FileName).Bold().FontSize(titleFont).FontColor(inkPrimary);
                                                    t.Span($"   {f.FormattedSize}").FontSize(titleFont - 1f).FontColor(inkMuted);
                                                });
                                                r.ConstantItem(120).AlignRight().Text(f.ActionKind.ToUpperInvariant()).FontSize(7.5f).Bold().FontColor(actionColor).LetterSpacing(0.06f);
                                            });

                                            // Edge-to-Edge 4-Frame Filmstrip for Video Clips (natural aspect height, zero wasted whitespace)
                                            if (!string.IsNullOrEmpty(stripPath) && File.Exists(stripPath))
                                            {
                                                try
                                                {
                                                    byte[] stripBytes = File.ReadAllBytes(stripPath);
                                                    // Verify valid PNG signature (89 50 4E 47) so a truncated/corrupt cached PNG never crashes PDF generation
                                                    if (stripBytes.Length > 24 &&
                                                        stripBytes[0] == 0x89 && stripBytes[1] == 0x50 && stripBytes[2] == 0x4E && stripBytes[3] == 0x47)
                                                    {
                                                        clipCol.Item().Border(0.6f).BorderColor(borderLight).Image(stripBytes).FitWidth();
                                                    }
                                                }
                                                catch { }
                                            }

                                            // 2-Column Metadata & Verification Details
                                            clipCol.Item().Row(metaRow =>
                                            {
                                                metaRow.Spacing(14);

                                                // Left Column: Video / File Metadata
                                                metaRow.ConstantItem(162).Column(left =>
                                                {
                                                    left.Spacing(1.8f);
                                                    void Field(string k, string v)
                                                    {
                                                        if (string.IsNullOrWhiteSpace(v)) return;
                                                        left.Item().Text(t =>
                                                        {
                                                            t.Span($"{k}: ").Bold().FontSize(metaFont).FontColor(inkPrimary);
                                                            t.Span(v).FontSize(metaFont).FontColor(inkSecondary);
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
                                                    right.Spacing(1.8f);
                                                    if (!string.IsNullOrWhiteSpace(f.HashValue))
                                                    {
                                                        right.Item().Text(t =>
                                                        {
                                                            t.Span($"{FormatHashLabel(f.HashAlgorithm)}: ").Bold().FontSize(metaFont).FontColor(inkPrimary);
                                                            t.Span(f.HashValue).FontSize(metaFont).FontColor(inkSecondary);
                                                        });
                                                    }

                                                    for (int d = 0; d < f.DestinationPaths.Count; d++)
                                                    {
                                                        int idx = d + 1;
                                                        string destPath = f.DestinationPaths[d];
                                                        right.Item().Text(t =>
                                                        {
                                                            t.Span($"Destination {idx}: ").Bold().FontSize(metaFont).FontColor(inkPrimary);
                                                            t.Span(destPath).FontSize(metaFont).FontColor(inkSecondary);
                                                        });
                                                    }

                                                    right.Item().Text(t =>
                                                    {
                                                        t.Span("Status: ").Bold().FontSize(metaFont).FontColor(inkPrimary);
                                                        t.Span(string.IsNullOrWhiteSpace(f.HashValue) ? f.Status : $"{f.Status} • {f.HashValue}").FontSize(metaFont).SemiBold().FontColor(verifiedGreen);
                                                    });

                                                    if (!string.IsNullOrWhiteSpace(f.ErrorDetail))
                                                    {
                                                        right.Item().Text($"Note: {f.ErrorDetail}").FontSize(metaFont).FontColor("#B45309");
                                                    }
                                                });
                                            });
                                        });
                                    }
                                }
                            }
                        });

                        // --- FILMRAUSCH FOOTER ---
                        page.Footer().BorderTop(1).BorderColor(goldHairline).PaddingTop(6).Row(row =>
                        {
                            row.RelativeItem().Text(t =>
                            {
                                t.Span("FILMRAUSCH").FontSize(7.5f).Bold().FontColor(goldAccent).LetterSpacing(0.12f);
                                t.Span("  DIT SUITE  •  ASC-MHL v2.0 Verified Transfer Logbook").FontSize(7.5f).FontColor(inkMuted);
                            });
                            row.ConstantItem(90).AlignRight().Text(t =>
                            {
                                t.Span("Page ").FontSize(7.5f).FontColor(inkMuted);
                                t.CurrentPageNumber().FontSize(7.5f).Bold().FontColor(inkPrimary);
                                t.Span(" / ").FontSize(7.5f).FontColor(inkMuted);
                                t.TotalPages().FontSize(7.5f).Bold().FontColor(inkPrimary);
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

        private static string? ResolveBrandLogoPath(string? customLogoPath)
        {
            if (!string.IsNullOrWhiteSpace(customLogoPath) && File.Exists(customLogoPath))
                return customLogoPath;

            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "Assets", "filmrausch-logo-pdf.svg"),
                Path.Combine(baseDir, "Assets", "filmrausch-logo-dark.png"),
                Path.Combine(baseDir, "Assets", "filmrausch-logo.png"),
                Path.Combine(baseDir, "Assets", "filmrausch-logo-dark.jpg"),
                Path.Combine(baseDir, "Assets", "filmrausch-logo.jpg")
            };
            return candidates.FirstOrDefault(File.Exists);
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

        private static readonly HashSet<string> _audioExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".wav", ".bwf", ".mp3", ".aac", ".flac", ".aif", ".aiff", ".m4a", ".ogg", ".opus", ".wma", ".caf"
        };

        private static bool IsAudioExtension(string ext) => !string.IsNullOrEmpty(ext) && _audioExts.Contains(ext);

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

        public static string SanitizeCsvCell(string? value) => Csv(value);

        private static string Csv(string? value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            string safe = value;
            // Neutralize spreadsheet formula injection (=, +, -, @, Tab, CR) when opened in Excel / Google Sheets
            if (safe[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            {
                safe = "'" + safe;
            }
            return "\"" + safe.Replace("\"", "\"\"") + "\"";
        }
    }
}
