using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO.Offload
{
    public sealed class RenamePreviewItem
    {
        public string OriginalRelativePath { get; init; } = string.Empty;
        public string RenamedRelativePath { get; init; } = string.Empty;
        public bool IsChanged => !string.Equals(OriginalRelativePath, RenamedRelativePath, StringComparison.Ordinal);
        public string DisplayArrow => IsChanged ? $"{OriginalRelativePath}  ➔  {RenamedRelativePath}" : $"{OriginalRelativePath} (unchanged)";
    }

    public sealed class RenameValidationResult
    {
        public bool IsValid { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public List<RenamePreviewItem> Previews { get; init; } = new();
    }

    /// <summary>
    /// Chained multi-rule Regex &amp; plain-text renamer capable of renaming BOTH files and folders
    /// sequentially, with live preview and Pre-Flight collision detection.
    /// </summary>
    public static class RegexRenameEngine
    {
        private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

        public static string ApplyToRelativePath(
            string relativePath,
            IReadOnlyList<RegexRenameRule>? rules,
            int folderCounter = 0,
            string? contextFolder = null,
            OffloadRequest? tokenContext = null)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return relativePath;

            var activeRules = rules?.Where(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern)).ToList()
                              ?? new List<RegexRenameRule>();

            var segments = relativePath
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0) return relativePath;

            string cleanContext = NormalizeContextSubPath(contextFolder);
            string contextLeaf = !string.IsNullOrEmpty(cleanContext)
                ? Path.GetFileName(cleanContext)
                : (segments.Length > 1 ? segments[^2] : string.Empty);

            var outSegments = new string[segments.Length];

            // Rename folder segments (all except last)
            for (int i = 0; i < segments.Length - 1; i++)
            {
                string seg = segments[i];
                foreach (var rule in activeRules)
                {
                    if (!rule.ApplyToFolders) continue;
                    seg = ApplySingleRule(seg, rule, folderCounter, contextLeaf, tokenContext);
                }
                outSegments[i] = SanitizeSegment(seg, segments[i]);
            }

            // Rename filename (last segment)
            string fileSeg = segments[^1];
            foreach (var rule in activeRules)
            {
                if (!rule.ApplyToFiles) continue;

                if (rule.IncludeExtension)
                {
                    fileSeg = ApplySingleRule(fileSeg, rule, folderCounter, contextLeaf, tokenContext);
                }
                else
                {
                    string ext = Path.GetExtension(fileSeg);
                    string stem = Path.GetFileNameWithoutExtension(fileSeg);
                    stem = ApplySingleRule(stem, rule, folderCounter, contextLeaf, tokenContext);
                    fileSeg = stem + ext;
                }
            }
            outSegments[^1] = SanitizeSegment(fileSeg, segments[^1]);

            string renamedRel = Path.Combine(outSegments);
            return string.IsNullOrEmpty(cleanContext)
                ? renamedRel
                : Path.Combine(cleanContext, renamedRel);
        }

        /// <summary>
        /// Resolves destination relative paths for an entire batch of files with per-folder counters
        /// that ALWAYS reset to 0 for every distinct destination folder, plus collision detection!
        /// Spec C10: Placeholders ({Project}, {ShootDay}, {Cam}, {Roll}, etc.) are resolved in BOTH
        /// search and replace fields BEFORE the regex runs. Literal braces use \{.
        /// </summary>
        public static (Dictionary<string, string> TargetBySource, RenameValidationResult Validation) ResolveBatchTargets(
            IEnumerable<string> sourceRelativePaths,
            IReadOnlyList<RegexRenameRule>? rules,
            IReadOnlyDictionary<string, string>? perFileContextFolders = null,
            int maxPreviewItems = 40,
            OffloadRequest? tokenContext = null)
        {
            var targetBySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ruleList = rules?.Where(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern)).ToList()
                           ?? new List<RegexRenameRule>();

            // 1. Validate regex syntax first (after resolving placeholders in pattern!)
            foreach (var rule in ruleList)
            {
                if (!rule.UseRegex) continue;
                try
                {
                    string resolvedPattern = ExpandPlaceholders(rule.Pattern, 0, string.Empty, tokenContext, isRegexPattern: true);
                    _ = new Regex(resolvedPattern, rule.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromMilliseconds(250));
                }
                catch (ArgumentException ex)
                {
                    return (targetBySource, new RenameValidationResult
                    {
                        IsValid = false,
                        ErrorMessage = $"Invalid Regex pattern '{rule.Pattern}': {ex.Message}"
                    });
                }
            }

            // 2. Apply rules with a per-folder counter that resets to 0 for every distinct destination folder!
            var counterByFolder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var seenTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var previews = new List<RenamePreviewItem>();

            try
            {
                foreach (var srcRel in sourceRelativePaths)
                {
                    string? ctx = null;
                    if (perFileContextFolders != null && perFileContextFolders.TryGetValue(srcRel, out var mappedCtx))
                    {
                        ctx = mappedCtx;
                    }

                    // Determine the destination folder key first (without filename counter) so counter resets per folder!
                    string probePath = ApplyToRelativePath(srcRel, ruleList, folderCounter: 0, contextFolder: ctx, tokenContext: tokenContext);
                    string folderKey = Path.GetDirectoryName(probePath) ?? string.Empty;

                    if (!counterByFolder.TryGetValue(folderKey, out int folderIdx))
                    {
                        folderIdx = 0;
                    }
                    counterByFolder[folderKey] = folderIdx + 1;

                    string renamed = folderIdx == 0
                        ? probePath
                        : ApplyToRelativePath(srcRel, ruleList, folderCounter: folderIdx, contextFolder: ctx, tokenContext: tokenContext);

                    if (seenTargets.TryGetValue(renamed, out string? otherSrc))
                    {
                        return (targetBySource, new RenameValidationResult
                        {
                            IsValid = false,
                            ErrorMessage = $"Rename collision: both '{otherSrc}' and '{srcRel}' rename to '{renamed}'. Adjust your regex rules or add a {{nnn}} counter!",
                            Previews = previews
                        });
                    }

                    seenTargets[renamed] = srcRel;
                    targetBySource[srcRel] = renamed;

                    if (previews.Count < maxPreviewItems)
                    {
                        previews.Add(new RenamePreviewItem
                        {
                            OriginalRelativePath = srcRel,
                            RenamedRelativePath = renamed
                        });
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return (targetBySource, new RenameValidationResult
                {
                    IsValid = false,
                    ErrorMessage = "Regex pattern timed out (catastrophic backtracking) — simplify the pattern.",
                    Previews = previews
                });
            }
            catch (ArgumentException ex)
            {
                return (targetBySource, new RenameValidationResult
                {
                    IsValid = false,
                    ErrorMessage = $"Invalid Regex replacement or pattern: {ex.Message}",
                    Previews = previews
                });
            }

            return (targetBySource, new RenameValidationResult
            {
                IsValid = true,
                Previews = previews
            });
        }

        public static RenameValidationResult ValidateAndPreview(
            IEnumerable<string> sourceRelativePaths,
            IReadOnlyList<RegexRenameRule>? rules,
            int maxPreviewItems = 40,
            IReadOnlyDictionary<string, string>? perFileContextFolders = null,
            OffloadRequest? tokenContext = null)
        {
            var (_, validation) = ResolveBatchTargets(sourceRelativePaths, rules, perFileContextFolders, maxPreviewItems, tokenContext);
            return validation;
        }

        private static string ApplySingleRule(
            string input,
            RegexRenameRule rule,
            int folderCounter,
            string contextLeaf,
            OffloadRequest? tokenContext)
        {
            if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(rule.Pattern))
                return input;

            // Spec C10: Resolve placeholders in BOTH search & replace BEFORE the regex runs!
            // Backreferences ($1, $2) stay intact; literal braces are written as \{.
            string pattern = ExpandPlaceholders(rule.Pattern, folderCounter, contextLeaf, tokenContext, isRegexPattern: rule.UseRegex);
            string replacement = ExpandPlaceholders(rule.Replacement ?? string.Empty, folderCounter, contextLeaf, tokenContext, isRegexPattern: false);

            if (rule.UseRegex)
            {
                var opts = rule.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
                return Regex.Replace(input, pattern, replacement, opts, TimeSpan.FromMilliseconds(250));
            }

            return input.Replace(pattern, replacement,
                rule.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        /// <summary>
        /// Expands all folder-structure &amp; counter placeholders ({Project}, {ShootDay}, {ShootDayName},
        /// {Date}, {yyyy}, {yy}, {mm}, {dd}, {Cam}, {Roll}, {CardName}, {OffloadName}, {nnn1}, {nnn}, {context}).
        /// Supports literal brace escaping via \{.
        /// </summary>
        public static string ExpandPlaceholders(
            string template,
            int folderCounter,
            string contextLeaf,
            OffloadRequest? tokenContext,
            bool isRegexPattern)
        {
            if (string.IsNullOrEmpty(template) || !template.Contains('{'))
                return template;

            const string LiteralBraceSentinel = "\uE001";
            string r = template.Replace(@"\{", LiteralBraceSentinel, StringComparison.Ordinal);

            // Counter & context tokens
            r = r.Replace("{nnnn1}", (folderCounter + 1).ToString("D4"), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{nnn1}", (folderCounter + 1).ToString("D3"), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{nn1}", (folderCounter + 1).ToString("D2"), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{n1}", (folderCounter + 1).ToString(), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{nnnn}", folderCounter.ToString("D4"), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{nnn}", folderCounter.ToString("D3"), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{nn}", folderCounter.ToString("D2"), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{n}", folderCounter.ToString(), StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{context}", contextLeaf, StringComparison.OrdinalIgnoreCase);
            r = r.Replace("{folder}", contextLeaf, StringComparison.OrdinalIgnoreCase);

            if (tokenContext != null)
            {
                DateTime dt = DateTime.TryParse(tokenContext.ShootDateIso, out var parsed) ? parsed : DateTime.Now;
                string cardName = string.Empty;
                try
                {
                    if (!string.IsNullOrWhiteSpace(tokenContext.SourcePath))
                    {
                        string trimmed = Path.TrimEndingDirectorySeparator(tokenContext.SourcePath);
                        string leaf = Path.GetFileName(trimmed);
                        cardName = string.IsNullOrWhiteSpace(leaf) ? trimmed.TrimEnd(':') : leaf;
                    }
                }
                catch { }

                string EscapeIfRegex(string val) => isRegexPattern ? Regex.Escape(val) : val;

                r = r.Replace("{Project}", EscapeIfRegex(tokenContext.ProjectName ?? string.Empty), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{ShootDay}", EscapeIfRegex(tokenContext.ShootDayNumber.ToString("D2")), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{ShootDayName}", EscapeIfRegex(tokenContext.ShootDayName ?? string.Empty), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{Date}", EscapeIfRegex(dt.ToString("yyyy-MM-dd")), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{yyyy}", EscapeIfRegex(dt.ToString("yyyy")), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{yy}", EscapeIfRegex(dt.ToString("yy")), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{mm}", EscapeIfRegex(dt.ToString("MM")), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{dd}", EscapeIfRegex(dt.ToString("dd")), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{Cam}", EscapeIfRegex(tokenContext.CameraLabel ?? string.Empty), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{Roll}", EscapeIfRegex(tokenContext.RollLabel ?? string.Empty), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{CardName}", EscapeIfRegex(cardName), StringComparison.OrdinalIgnoreCase);
                r = r.Replace("{OffloadName}", EscapeIfRegex(tokenContext.CustomOffloadName ?? string.Empty), StringComparison.OrdinalIgnoreCase);
            }

            // Restore escaped literal braces (\{ -> \{ in regex pattern so regex doesn't treat it as a quantifier; { in replacement/plain)
            return r.Replace(LiteralBraceSentinel, isRegexPattern ? @"\{" : "{", StringComparison.Ordinal);
        }

        public static string NormalizeContextSubPath(string? contextFolder)
        {
            if (string.IsNullOrWhiteSpace(contextFolder)) return string.Empty;
            var segs = contextFolder
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => SanitizeSegment(s, string.Empty))
                .Where(s => !string.IsNullOrEmpty(s))
                .ToArray();
            return segs.Length > 0 ? Path.Combine(segs) : string.Empty;
        }

        private static string SanitizeSegment(string candidate, string fallback)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return fallback;
            var cleaned = new string(candidate.Trim().Select(ch => InvalidChars.Contains(ch) ? '_' : ch).ToArray()).Trim('.', ' ');
            if (string.IsNullOrWhiteSpace(cleaned) || cleaned == "." || cleaned == "..")
                return fallback;
            return cleaned;
        }
    }
}
