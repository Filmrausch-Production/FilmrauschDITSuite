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

        public static string ApplyToRelativePath(string relativePath, IReadOnlyList<RegexRenameRule>? rules)
        {
            if (string.IsNullOrWhiteSpace(relativePath) || rules == null || rules.Count == 0)
                return relativePath;

            var activeRules = rules.Where(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern)).ToList();
            if (activeRules.Count == 0)
                return relativePath;

            var segments = relativePath
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0) return relativePath;

            var outSegments = new string[segments.Length];

            // Rename folder segments (all except last)
            for (int i = 0; i < segments.Length - 1; i++)
            {
                string seg = segments[i];
                foreach (var rule in activeRules)
                {
                    if (!rule.ApplyToFolders) continue;
                    seg = ApplySingleRule(seg, rule);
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
                    fileSeg = ApplySingleRule(fileSeg, rule);
                }
                else
                {
                    string ext = Path.GetExtension(fileSeg);
                    string stem = Path.GetFileNameWithoutExtension(fileSeg);
                    stem = ApplySingleRule(stem, rule);
                    fileSeg = stem + ext;
                }
            }
            outSegments[^1] = SanitizeSegment(fileSeg, segments[^1]);

            return Path.Combine(outSegments);
        }

        public static RenameValidationResult ValidateAndPreview(
            IEnumerable<string> sourceRelativePaths,
            IReadOnlyList<RegexRenameRule>? rules,
            int maxPreviewItems = 40)
        {
            var ruleList = rules?.Where(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern)).ToList()
                           ?? new List<RegexRenameRule>();

            // 1. Validate regex syntax first
            foreach (var rule in ruleList)
            {
                if (!rule.UseRegex) continue;
                try
                {
                    _ = new Regex(rule.Pattern, rule.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None, TimeSpan.FromMilliseconds(250));
                }
                catch (ArgumentException ex)
                {
                    return new RenameValidationResult
                    {
                        IsValid = false,
                        ErrorMessage = $"Invalid Regex pattern '{rule.Pattern}': {ex.Message}"
                    };
                }
            }

            // 2. Apply rules & detect filename collisions
            var seenTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var previews = new List<RenamePreviewItem>();

            foreach (var srcRel in sourceRelativePaths)
            {
                string renamed = ApplyToRelativePath(srcRel, ruleList);
                if (seenTargets.TryGetValue(renamed, out string? otherSrc))
                {
                    return new RenameValidationResult
                    {
                        IsValid = false,
                        ErrorMessage = $"Rename collision: both '{otherSrc}' and '{srcRel}' rename to '{renamed}'. Adjust your regex rules!",
                        Previews = previews
                    };
                }
                seenTargets[renamed] = srcRel;

                if (previews.Count < maxPreviewItems)
                {
                    previews.Add(new RenamePreviewItem
                    {
                        OriginalRelativePath = srcRel,
                        RenamedRelativePath = renamed
                    });
                }
            }

            return new RenameValidationResult
            {
                IsValid = true,
                Previews = previews
            };
        }

        private static string ApplySingleRule(string input, RegexRenameRule rule)
        {
            if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(rule.Pattern))
                return input;

            string replacement = rule.Replacement ?? string.Empty;

            if (rule.UseRegex)
            {
                var opts = rule.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None;
                return Regex.Replace(input, rule.Pattern, replacement, opts, TimeSpan.FromMilliseconds(250));
            }

            return input.Replace(rule.Pattern, replacement,
                rule.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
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
