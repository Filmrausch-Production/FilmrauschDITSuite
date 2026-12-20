using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace FilmrauschDITSuite.Core.Theming
{
    /// <summary>
    /// Converts raw GitHub Release Markdown into clean, readable plain text for the Updates &amp; Maintenance
    /// changelog viewer (fixes Audit Bug: raw **Added**, ### headings, and `backticks` showing verbatim).
    /// </summary>
    public static class ChangelogFormatter
    {
        private static readonly Regex HeadingRegex = new(@"^\s{0,3}#{1,6}\s+(.+)$", RegexOptions.Compiled);
        private static readonly Regex BulletRegex = new(@"^\s*[-*+]\s+(.+)$", RegexOptions.Compiled);
        private static readonly Regex BoldRegex = new(@"\*\*(.+?)\*\*|__(.+?)__", RegexOptions.Compiled);
        private static readonly Regex ItalicRegex = new(@"(?<!\*)\*(?!\*)(.+?)(?<!\*)\*(?!\*)", RegexOptions.Compiled);
        private static readonly Regex InlineCodeRegex = new(@"`([^`]+)`", RegexOptions.Compiled);
        private static readonly Regex LinkRegex = new(@"\[([^\]]+)\]\(([^)]+)\)", RegexOptions.Compiled);

        public static string FormatForDisplay(string? rawMarkdown)
        {
            if (string.IsNullOrWhiteSpace(rawMarkdown))
                return string.Empty;

            var lines = rawMarkdown.Replace("\r\n", "\n").Split('\n');
            var output = new List<string>(lines.Length);

            foreach (var rawLine in lines)
            {
                string line = rawLine.TrimEnd();

                if (string.IsNullOrWhiteSpace(line))
                {
                    if (output.Count > 0 && output[^1].Length > 0)
                        output.Add(string.Empty);
                    continue;
                }

                // Skip horizontal rules like --- or ***
                string trimmed = line.Trim();
                if (trimmed is "---" or "***" or "___")
                    continue;

                var headingMatch = HeadingRegex.Match(line);
                if (headingMatch.Success)
                {
                    string title = CleanInline(headingMatch.Groups[1].Value).ToUpperInvariant();
                    if (output.Count > 0 && output[^1].Length > 0)
                        output.Add(string.Empty);
                    output.Add(title);
                    continue;
                }

                var bulletMatch = BulletRegex.Match(line);
                if (bulletMatch.Success)
                {
                    output.Add("• " + CleanInline(bulletMatch.Groups[1].Value));
                    continue;
                }

                output.Add(CleanInline(line));
            }

            return string.Join(Environment.NewLine, output).Trim();
        }

        private static string CleanInline(string text)
        {
            string s = LinkRegex.Replace(text, "$1 ($2)");
            s = InlineCodeRegex.Replace(s, "$1");
            s = BoldRegex.Replace(s, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            s = ItalicRegex.Replace(s, "$1");
            return s.Trim();
        }
    }
}
