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
    public enum ReportDensityMode
    {
        CompactWithStrips,
        CompactTable
    }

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
        public int StripFrameCount { get; set; } = 4;
        public ReportDensityMode DensityMode { get; set; } = ReportDensityMode.CompactWithStrips;
        public int MaxThumbnailsPerReport { get; set; } = 120;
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
                            int stripCount = Math.Clamp(options.StripFrameCount, 1, 12);
                            string? cachedPng = _mediaCache.GetOrCreateContactStrip(item.OnlinePath, f.HashValue, f.DurationSeconds, _mediaProbe, stripCount);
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

                long totalBytes = records.Sum(r => r.EffectiveTotalBytesTransferred);
                int totalVerified = records.Sum(r => r.VerifiedFilesCount);
                int totalUnverified = records.Sum(r => r.UnverifiedFilesCount);
                int totalMoved = records.Sum(r => r.FilesMoved);
                int totalDeleted = records.Sum(r => r.FilesDeleted);
                int totalSkipped = records.Sum(r => r.FilesSkippedLocked + r.FilesFailed);
                double avgSpeed = records.Where(r => r.AverageSpeedMBps > 0.05).Select(r => r.AverageSpeedMBps).DefaultIfEmpty(0).Average();

                // Build compact Destination Legend (D1 = root1, D2 = root2...) printed once in the running header!
                var destLegend = BuildDestinationLegend(records);
                string legendLine = destLegend.Count > 0
                    ? string.Join("   |   ", destLegend.Select(kv => $"{kv.Code} = {kv.Root}"))
                    : string.Empty;

                string? resolvedLogoPath = ResolveBrandLogoPath(options.CustomLogoPath);
                bool hasLogo = !string.IsNullOrEmpty(resolvedLogoPath);

                // Filmrausch Light Editorial Palette (always light for print)
                const string inkPrimary = "#0F1A2B";
                const string inkSecondary = "#334155";
                const string inkMuted = "#566174";
                const string goldAccent = "#7A5A10";
                const string goldHairline = "#E3C98F";
                const string ivorySurface = "#F8F6F1";
                const string borderLight = "#E4DFD3";
                const string verifiedGreen = "#0A7A53";
                const string warnAmber = "#935300";
                const string dangerRed = "#B3261E";

                static string StateColor(string state) => state switch
                {
                    "Verified" => verifiedGreen,
                    "Copied (unverified)" or "Skipped" => warnAmber,
                    "Incomplete" or "Failed" or "Deleted" => dangerRed,
                    "Moved" => "#17609F",
                    _ => inkSecondary
                };

                Document.Create(container =>
                {
                    container.Page(page =>
                    {
                        page.Size(PageSizes.A4);
                        page.Margin(34); // ~12 mm print margins (Section 12)
                        page.PageColor(Colors.White);
                        page.DefaultTextStyle(x => x.FontSize(8.2f).FontColor(inkPrimary));

                        // --- SLIM RUNNING HEADER ON EVERY PAGE (with Destination Legend!) ---
                        page.Header().PaddingBottom(6).Column(headerCol =>
                        {
                            headerCol.Item().Height(2.5f).Background(goldHairline);

                            headerCol.Item().PaddingTop(6).Row(row =>
                            {
                                if (hasLogo)
                                {
                                    try
                                    {
                                        bool isSvg = resolvedLogoPath!.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
                                        byte[] logoBytes = File.ReadAllBytes(resolvedLogoPath!);
                                        if (logoBytes.Length > 0)
                                        {
                                            var logoSlot = row.ConstantItem(isSvg ? 96 : 46).MaxHeight(30).PaddingRight(10).AlignMiddle();
                                            if (isSvg) logoSlot.Svg(Encoding.UTF8.GetString(logoBytes)).FitArea();
                                            else logoSlot.Image(logoBytes).FitArea();
                                        }
                                    }
                                    catch { }
                                }

                                row.RelativeItem().Column(col =>
                                {
                                    col.Item().Text(t =>
                                    {
                                        t.Span("FILMRAUSCH ").FontSize(7.5f).Bold().FontColor(goldAccent).LetterSpacing(0.14f);
                                        t.Span($"•  {options.ReportTitle}").FontSize(7.2f).SemiBold().FontColor(inkMuted);
                                    });
                                    col.Item().Text(options.ProjectName).FontSize(14).Bold().FontColor(inkPrimary);
                                });

                                row.ConstantItem(165).AlignRight().AlignMiddle().Column(col =>
                                {
                                    col.Item().AlignRight().Background(ivorySurface).Border(0.8f).BorderColor(goldHairline).PaddingVertical(2.5f).PaddingHorizontal(8)
                                        .Text($"{options.ShootDayDisplay}  •  {options.ShootDateDisplay}").FontSize(8.5f).Bold().FontColor(inkPrimary);
                                    col.Item().PaddingTop(2).AlignRight().Text(t =>
                                    {
                                        t.Span($"Generated {DateTime.Now:dd.MM.yyyy HH:mm}  •  Page ").FontSize(7).FontColor(inkMuted);
                                        t.CurrentPageNumber().FontSize(7).Bold().FontColor(inkPrimary);
                                        t.Span("/").FontSize(7).FontColor(inkMuted);
                                        t.TotalPages().FontSize(7).Bold().FontColor(inkPrimary);
                                    });
                                });
                            });

                            var credits = new List<(string Label, string Value)>();
                            if (!string.IsNullOrWhiteSpace(options.ProductionCompany)) credits.Add(("Production", options.ProductionCompany));
                            if (!string.IsNullOrWhiteSpace(options.Client)) credits.Add(("Client", options.Client));
                            if (!string.IsNullOrWhiteSpace(options.Director)) credits.Add(("Director", options.Director));
                            if (!string.IsNullOrWhiteSpace(options.Cinematographer)) credits.Add(("DoP", options.Cinematographer));
                            if (!string.IsNullOrWhiteSpace(options.DitOperator)) credits.Add(("DIT", options.DitOperator));

                            if (credits.Count > 0)
                            {
                                headerCol.Item().PaddingTop(4).BorderTop(0.4f).BorderColor(borderLight).PaddingTop(3).Row(credRow =>
                                {
                                    credRow.Spacing(12);
                                    foreach (var (lbl, val) in credits)
                                    {
                                        credRow.AutoItem().Text(t =>
                                        {
                                            t.Span($"{lbl}: ").FontSize(7).Bold().FontColor(goldAccent);
                                            t.Span(val).FontSize(7.2f).FontColor(inkSecondary);
                                        });
                                    }
                                });
                            }

                            if (!string.IsNullOrEmpty(legendLine))
                            {
                                headerCol.Item().PaddingTop(3).Background(ivorySurface).Border(0.4f).BorderColor(borderLight).PaddingVertical(2.5f).PaddingHorizontal(6)
                                    .Text(legendLine).FontSize(7).FontFamily("Consolas").FontColor(inkSecondary);
                            }
                            else
                            {
                                headerCol.Item().PaddingTop(4).Height(0.6f).Background(borderLight);
                            }
                        });

                        // --- CONTINUOUS PAGE FLOW CONTENT (Clips start right on Page 1 — zero giant blank bottoms!) ---
                        page.Content().PaddingVertical(4).Column(col =>
                        {
                            col.Spacing(7);

                            // 1. Tight KPI Summary Strip (Verified files strictly counts verified clips only!)
                            col.Item().Background(ivorySurface).Border(0.8f).BorderColor(borderLight).PaddingVertical(6).PaddingHorizontal(10).Row(row =>
                            {
                                void Stat(string label, string value, string color = inkPrimary)
                                {
                                    row.RelativeItem().Column(c =>
                                    {
                                        c.Item().Text(label).FontSize(7).Bold().FontColor(goldAccent);
                                        c.Item().Text(value).FontSize(11).Bold().FontColor(color);
                                    });
                                }

                                Stat("Transfers", records.Count.ToString());
                                Stat("Total data", TransferFileRecord.FormatBytes(totalBytes));
                                Stat("Verified files", totalVerified.ToString(), verifiedGreen);
                                if (totalUnverified > 0)
                                    Stat("Unverified", totalUnverified.ToString(), warnAmber);
                                Stat("Moved / Deleted", $"{totalMoved} / {totalDeleted}");
                                Stat("Avg speed", avgSpeed > 0.05 ? $"{avgSpeed:F1} MB/s" : "—");
                                if (totalSkipped > 0)
                                    Stat("Skipped / Fail", totalSkipped.ToString(), warnAmber);
                            });

                            // 2. Compact Transfer Runs Summary Table
                            col.Item().Table(table =>
                            {
                                table.ColumnsDefinition(cols =>
                                {
                                    cols.ConstantColumn(44);
                                    cols.RelativeColumn(2.8f);
                                    cols.ConstantColumn(86);
                                    cols.ConstantColumn(52);
                                    cols.ConstantColumn(54);
                                    cols.RelativeColumn(1.5f);
                                });

                                table.Header(header =>
                                {
                                    void H(string txt) => header.Cell().Background(inkPrimary).BorderBottom(1.2f).BorderColor(goldHairline).PaddingVertical(4).PaddingHorizontal(4)
                                        .Text(txt).FontSize(7).Bold().FontColor(goldHairline);
                                    H("Time"); H("Job / Profile"); H("Status"); H("Data"); H("Speed"); H("Summary");
                                });

                                bool alt = false;
                                foreach (var rec in records)
                                {
                                    string bg = alt ? ivorySurface : "#FFFFFF";
                                    alt = !alt;
                                    string statusCol = rec.Status == "Completed" ? verifiedGreen : rec.Status is "Partial" or "Cancelled" ? warnAmber : dangerRed;

                                    table.Cell().Background(bg).BorderBottom(0.4f).BorderColor(borderLight).Padding(3.5f).Text(rec.StartedUtc.ToLocalTime().ToString("HH:mm")).FontSize(7.5f).FontColor(inkSecondary);
                                    table.Cell().Background(bg).BorderBottom(0.4f).BorderColor(borderLight).Padding(3.5f).Text(rec.JobName).FontSize(7.5f).Bold().FontColor(inkPrimary);
                                    table.Cell().Background(bg).BorderBottom(0.4f).BorderColor(borderLight).Padding(3.5f).Text(rec.StatusWithPhaseDisplay).FontSize(7.2f).Bold().FontColor(statusCol);
                                    table.Cell().Background(bg).BorderBottom(0.4f).BorderColor(borderLight).Padding(3.5f).Text(rec.TotalSizeDisplay).FontSize(7.5f).SemiBold();
                                    table.Cell().Background(bg).BorderBottom(0.4f).BorderColor(borderLight).Padding(3.5f).Text(rec.SpeedDisplay).FontSize(7.5f).FontColor(inkSecondary);
                                    table.Cell().Background(bg).BorderBottom(0.4f).BorderColor(borderLight).Padding(3.5f).Text(rec.SummaryCountsText).FontSize(7).FontColor(inkMuted);
                                }
                            });

                            // 3. Detailed Clip Ledger — Compact Table Mode (>=40 clips/page) OR Compact Cards with Strips (>=10 clips/page)
                            if (options.IncludeFileDetails)
                            {
                                foreach (var rec in records)
                                {
                                    if (rec.Files.Count == 0) continue;

                                    // Slim run subheading
                                    col.Item().PaddingTop(3).BorderBottom(0.8f).BorderColor(goldHairline).PaddingBottom(2).Row(r =>
                                    {
                                        r.RelativeItem().Text(t =>
                                        {
                                            t.Span(rec.JobName).FontSize(9).Bold().FontColor(inkPrimary);
                                            t.Span($"  •  {rec.TimeRangeDisplay}  •  {rec.StatusWithPhaseDisplay}").FontSize(7.5f).FontColor(inkMuted);
                                        });
                                        r.ConstantItem(170).AlignRight().Text(
                                            $"{rec.Files.Count} clip(s) · {rec.VerifiedFilesCount} verified · {rec.TotalSizeDisplay}")
                                            .FontSize(7.5f).SemiBold().FontColor(inkSecondary);
                                    });

                                    if (options.DensityMode == ReportDensityMode.CompactTable)
                                    {
                                        // COMPACT TABLE MODE (~40–45 rows per A4 page, repeating table header!)
                                        col.Item().Table(clipTable =>
                                        {
                                            clipTable.ColumnsDefinition(c =>
                                            {
                                                c.ConstantColumn(20);  // #
                                                c.RelativeColumn(2.4f); // Clip
                                                c.ConstantColumn(44);  // Size
                                                c.ConstantColumn(52);  // TC In
                                                c.ConstantColumn(40);  // Dur
                                                c.ConstantColumn(50);  // Codec
                                                c.ConstantColumn(74);  // Hash (16)
                                                c.ConstantColumn(48);  // Dest
                                                c.ConstantColumn(64);  // State
                                            });

                                            clipTable.Header(h =>
                                            {
                                                void TH(string txt) => h.Cell().Background(ivorySurface).BorderBottom(0.8f).BorderColor(goldHairline).PaddingVertical(2.5f).PaddingHorizontal(3)
                                                    .Text(txt).FontSize(7).Bold().FontColor(inkPrimary);
                                                TH("#"); TH("Clip"); TH("Size"); TH("TC In"); TH("Dur"); TH("Codec"); TH("Hash"); TH("Dest"); TH("State");
                                            });

                                            int rowNum = 0;
                                            foreach (var f in rec.Files)
                                            {
                                                rowNum++;
                                                string rowBg = (rowNum % 2 == 0) ? ivorySurface : "#FFFFFF";
                                                string state = f.NormalizedState;
                                                string stCol = StateColor(state);
                                                string shortHash = string.IsNullOrWhiteSpace(f.HashValue)
                                                    ? "—"
                                                    : (f.HashValue.Length > 16 ? f.HashValue.Substring(0, 16) : f.HashValue);
                                                string destCodes = FormatShortDestinationCodes(f, destLegend);

                                                void TD(string txt, string color = inkSecondary, bool bold = false, bool mono = false)
                                                {
                                                    var t = clipTable.Cell().Background(rowBg).BorderBottom(0.3f).BorderColor(borderLight).PaddingVertical(2).PaddingHorizontal(3)
                                                        .Text(txt).FontSize(7).FontColor(color);
                                                    if (bold) t.Bold();
                                                    if (mono) t.FontFamily("Consolas");
                                                }

                                                TD(rowNum.ToString(), inkMuted);
                                                TD(f.FileName, inkPrimary, bold: true);
                                                TD(f.FormattedSize, inkSecondary, mono: true);
                                                TD(string.IsNullOrWhiteSpace(f.TimeCode) ? "—" : f.TimeCode, inkMuted, mono: true);
                                                TD(string.IsNullOrWhiteSpace(f.Duration) ? "—" : f.Duration, inkMuted, mono: true);
                                                TD(string.IsNullOrWhiteSpace(f.Codec) ? "—" : f.Codec, inkMuted);
                                                TD(shortHash, inkMuted, mono: true);
                                                TD(destCodes, inkSecondary, mono: true);
                                                TD(state, stCol, bold: true);
                                            }
                                        });
                                        continue;
                                    }

                                    // FULL-WIDTH FILMSTRIP ON TOP + COMPACT DETAILS BENEATH
                                    // Max height is capped to the exact height of a full-width 4-still 16:9 strip on A4:
                                    // (595pt - 2*34pt) * 9 / (4 * 16) = 527 * 9 / 64 = 74.1pt
                                    const float maxStripHeightPt = 74.1f;

                                    foreach (var f in rec.Files)
                                    {
                                        string stripKey = $"{rec.RecordId}|{f.RelativePath}";
                                        stripByFileKey.TryGetValue(stripKey, out string? stripPath);
                                        bool hasValidStrip = options.IncludeFourFrameStrips && !string.IsNullOrEmpty(stripPath) && File.Exists(stripPath);
                                        byte[]? stripBytes = null;
                                        if (hasValidStrip)
                                        {
                                            try
                                            {
                                                var raw = File.ReadAllBytes(stripPath!);
                                                if (raw.Length > 24 && raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47)
                                                    stripBytes = raw;
                                            }
                                            catch { }
                                        }

                                        string state = f.NormalizedState;
                                        string stCol = StateColor(state);
                                        string destBadges = FormatShortDestinationStatus(f, destLegend, state);

                                        var metaParts = new List<string>(6);
                                        if (!string.IsNullOrWhiteSpace(f.Framerate)) metaParts.Add($"{f.Framerate} fps");
                                        if (!string.IsNullOrWhiteSpace(f.TimeCode)) metaParts.Add($"TC {f.TimeCode}");
                                        if (f.IsVideoClip || !string.IsNullOrWhiteSpace(f.Dimensions)) metaParts.Add("Video");
                                        else if (IsAudioExtension(Path.GetExtension(f.FileName))) metaParts.Add("Audio");
                                        if (!string.IsNullOrWhiteSpace(f.Dimensions)) metaParts.Add(f.Dimensions);
                                        if (!string.IsNullOrWhiteSpace(f.Codec)) metaParts.Add(f.Codec);
                                        if (!string.IsNullOrWhiteSpace(f.Duration)) metaParts.Add(f.Duration);
                                        string metaLine = metaParts.Count > 0 ? string.Join("  |  ", metaParts) : f.RelativePath;

                                        col.Item().ShowEntire().BorderBottom(0.4f).BorderColor(borderLight).PaddingVertical(4).Column(cardCol =>
                                        {
                                            cardCol.Spacing(3);

                                            // Top: Full-width N-still contact strip (capped at 4-still full-width height = 74.1pt)
                                            if (stripBytes != null)
                                            {
                                                cardCol.Item().AlignCenter().MaxHeight(maxStripHeightPt)
                                                    .Border(0.4f).BorderColor(borderLight).Image(stripBytes).FitArea();
                                            }

                                            // Beneath: 3 tight lines (Title+Size+State | Compact Metadata | Hash+D1/D2 status)
                                            cardCol.Item().Column(info =>
                                            {
                                                info.Spacing(1.5f);

                                                // Line 1: Bold clip name + size + single consistent state chip
                                                info.Item().Row(r1 =>
                                                {
                                                    r1.RelativeItem().Text(t =>
                                                    {
                                                        t.Span(f.FileName).Bold().FontSize(8.5f).FontColor(inkPrimary);
                                                        t.Span($"   {f.FormattedSize}").FontSize(7.5f).FontColor(inkMuted);
                                                    });
                                                    r1.AutoItem().Background(ivorySurface).Border(0.6f).BorderColor(stCol).PaddingVertical(1).PaddingHorizontal(5)
                                                        .Text(state).FontSize(7).Bold().FontColor(stCol);
                                                });

                                                // Line 2: Compact 1-line technical facts
                                                info.Item().Text(metaLine).FontSize(7.2f).FontColor(inkSecondary);

                                                // Line 3: Monospace hash + short D1/D2 destination badges
                                                info.Item().Text(t =>
                                                {
                                                    if (!string.IsNullOrWhiteSpace(f.HashValue))
                                                    {
                                                        t.Span($"{FormatHashLabel(f.HashAlgorithm)}: ").FontSize(7).Bold().FontColor(inkPrimary);
                                                        t.Span(f.HashValue).FontSize(7).FontFamily("Consolas").FontColor(inkMuted);
                                                        if (!string.IsNullOrEmpty(destBadges))
                                                            t.Span("   •   ").FontSize(7).FontColor(inkMuted);
                                                    }
                                                    if (!string.IsNullOrEmpty(destBadges))
                                                    {
                                                        t.Span(destBadges).FontSize(7).SemiBold().FontColor(stCol);
                                                    }
                                                    if (!string.IsNullOrWhiteSpace(f.ErrorDetail))
                                                    {
                                                        t.Span($"   •   {f.ErrorDetail}").FontSize(7).FontColor(warnAmber);
                                                    }
                                                });
                                            });
                                        });
                                    }
                                }
                            }
                        });

                        // --- FILMRAUSCH FOOTER ---
                        page.Footer().BorderTop(0.8f).BorderColor(goldHairline).PaddingTop(4).Row(row =>
                        {
                            row.RelativeItem().Text(t =>
                            {
                                t.Span("FILMRAUSCH ").FontSize(7).Bold().FontColor(goldAccent).LetterSpacing(0.1f);
                                t.Span("DIT Suite  •  ASC-MHL v2.0 covers verified files only").FontSize(7).FontColor(inkMuted);
                            });
                            row.ConstantItem(80).AlignRight().Text(t =>
                            {
                                t.Span("Page ").FontSize(7).FontColor(inkMuted);
                                t.CurrentPageNumber().FontSize(7).Bold().FontColor(inkPrimary);
                                t.Span(" of ").FontSize(7).FontColor(inkMuted);
                                t.TotalPages().FontSize(7).Bold().FontColor(inkPrimary);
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

        private static List<(string Code, string Root)> BuildDestinationLegend(IReadOnlyList<TransferRecord> records)
        {
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rec in records)
            {
                foreach (var loc in rec.Locations)
                {
                    string clean = (loc ?? string.Empty).Trim().TrimEnd('\\', '/');
                    if (!string.IsNullOrEmpty(clean) && seen.Add(clean))
                        roots.Add(clean);
                }
                foreach (var f in rec.Files)
                {
                    foreach (var dp in f.DestinationPaths)
                    {
                        string? dir = Path.GetDirectoryName(dp)?.TrimEnd('\\', '/');
                        if (!string.IsNullOrEmpty(dir) && seen.Add(dir))
                            roots.Add(dir);
                    }
                }
            }

            // Keep top 6 distinct destination roots for a compact header legend
            return roots.Take(6).Select((r, i) => ($"D{i + 1}", r)).ToList();
        }

        private static string FormatShortDestinationCodes(TransferFileRecord f, List<(string Code, string Root)> legend)
        {
            if (f.DestinationPaths.Count == 0) return "—";
            var codes = new List<string>();
            foreach (var dp in f.DestinationPaths)
            {
                var match = legend.FirstOrDefault(l => dp.StartsWith(l.Root, StringComparison.OrdinalIgnoreCase));
                codes.Add(string.IsNullOrEmpty(match.Code) ? "Dst" : match.Code);
            }
            return string.Join(", ", codes.Distinct());
        }

        private static string FormatShortDestinationStatus(TransferFileRecord f, List<(string Code, string Root)> legend, string normalizedState)
        {
            if (f.DestinationPaths.Count == 0) return string.Empty;
            string shortWord = normalizedState switch
            {
                "Verified" => "verified",
                "Copied (unverified)" => "unverified",
                "Incomplete" => "incomplete",
                "Failed" => "failed",
                "Skipped" => "skipped",
                _ => normalizedState.ToLowerInvariant()
            };
            var parts = new List<string>();
            foreach (var dp in f.DestinationPaths)
            {
                var match = legend.FirstOrDefault(l => dp.StartsWith(l.Root, StringComparison.OrdinalIgnoreCase));
                string label = string.IsNullOrEmpty(match.Code) ? dp : $"{match.Code} {shortWord}";
                if (!parts.Contains(label)) parts.Add(label);
            }
            return string.Join("  ·  ", parts);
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
