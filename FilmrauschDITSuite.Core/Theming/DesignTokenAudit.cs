using System;
using System.Collections.Generic;
using System.Globalization;

namespace FilmrauschDITSuite.Core.Theming
{
    public sealed record ContrastCheckPair(string Theme, string Name, string ForegroundHex, string BackgroundHex, double MinRatio);

    /// <summary>
    /// Canonical Board 20 Design Tokens (Dark & Light) and WCAG 2.1 contrast ratio audit.
    /// Used by automated CI tests to ensure every text/surface pair meets WCAG AA.
    /// </summary>
    public static class DesignTokenAudit
    {
        public static readonly IReadOnlyDictionary<string, string> DarkTokens = new Dictionary<string, string>
        {
            ["--bg0"] = "#070b11",
            ["--bg1"] = "#0c121b",
            ["--bg2"] = "#111a28",
            ["--fld"] = "#080d15",
            ["--ln"] = "#1f2a3b",
            ["--ln2"] = "#2c3a50",
            ["--tx"] = "#e8edf5",
            ["--tx2"] = "#97a3b8",
            ["--gold"] = "#e3c98f",
            ["--ink"] = "#1a1407",
            ["--gtx"] = "#e3c98f",
            ["--gbg"] = "#2a2210",
            ["--mint"] = "#34d399",
            ["--mbg"] = "#0b2a21",
            ["--blue"] = "#7cc0ff",
            ["--bbg"] = "#0d2236",
            ["--amb"] = "#f5b14c",
            ["--abg"] = "#2e2009",
            ["--red"] = "#ff8a8a",
            ["--rbg"] = "#331212",
            ["--rail"] = "#0a1220",
            ["--railtx"] = "#aeb9cc"
        };

        public static readonly IReadOnlyDictionary<string, string> LightTokens = new Dictionary<string, string>
        {
            ["--bg0"] = "#f2f0ea",
            ["--bg1"] = "#ffffff",
            ["--bg2"] = "#f8f6f1",
            ["--fld"] = "#ffffff",
            ["--ln"] = "#e4dfd3",
            ["--ln2"] = "#cdc6b4",
            ["--tx"] = "#0f1a2b",
            ["--tx2"] = "#566174",
            ["--gold"] = "#e3c98f",
            ["--ink"] = "#1a1407",
            ["--gtx"] = "#7a5a10",
            ["--gbg"] = "#f7ecd0",
            ["--mint"] = "#0a7a53",
            ["--mbg"] = "#dff3ea",
            ["--blue"] = "#17609f",
            ["--bbg"] = "#e1edf9",
            ["--amb"] = "#935300",
            ["--abg"] = "#fbeccd",
            ["--red"] = "#b3261e",
            ["--rbg"] = "#fbe3e0",
            ["--rail"] = "#0f1a2b",
            ["--railtx"] = "#b9c4d6"
        };

        public static IReadOnlyList<ContrastCheckPair> GetRequiredPairs()
        {
            return new List<ContrastCheckPair>
            {
                // Dark theme pairs (Board 20 WCAG AA table)
                new("Dark", "Primary text on canvas (--tx on --bg0)", DarkTokens["--tx"], DarkTokens["--bg0"], 4.5),
                new("Dark", "Primary text on card (--tx on --bg1)", DarkTokens["--tx"], DarkTokens["--bg1"], 4.5),
                new("Dark", "Primary text on raised (--tx on --bg2)", DarkTokens["--tx"], DarkTokens["--bg2"], 4.5),
                new("Dark", "Secondary text on card (--tx2 on --bg1)", DarkTokens["--tx2"], DarkTokens["--bg1"], 4.5),
                new("Dark", "Secondary text on raised (--tx2 on --bg2)", DarkTokens["--tx2"], DarkTokens["--bg2"], 4.5),
                new("Dark", "Primary button text (--ink on --gold)", DarkTokens["--ink"], DarkTokens["--gold"], 4.5),
                new("Dark", "Gold chip (--gtx on --gbg)", DarkTokens["--gtx"], DarkTokens["--gbg"], 4.5),
                new("Dark", "OK chip (--mint on --mbg)", DarkTokens["--mint"], DarkTokens["--mbg"], 4.5),
                new("Dark", "Info chip (--blue on --bbg)", DarkTokens["--blue"], DarkTokens["--bbg"], 4.5),
                new("Dark", "Warning chip (--amb on --abg)", DarkTokens["--amb"], DarkTokens["--abg"], 4.5),
                new("Dark", "Danger chip (--red on --rbg)", DarkTokens["--red"], DarkTokens["--rbg"], 4.5),
                new("Dark", "Rail text (--railtx on --rail)", DarkTokens["--railtx"], DarkTokens["--rail"], 4.5),

                // Light theme pairs (Board 20 WCAG AA table)
                new("Light", "Primary text on canvas (--tx on --bg0)", LightTokens["--tx"], LightTokens["--bg0"], 4.5),
                new("Light", "Primary text on card (--tx on --bg1)", LightTokens["--tx"], LightTokens["--bg1"], 4.5),
                new("Light", "Primary text on raised (--tx on --bg2)", LightTokens["--tx"], LightTokens["--bg2"], 4.5),
                new("Light", "Secondary text on card (--tx2 on --bg1)", LightTokens["--tx2"], LightTokens["--bg1"], 4.5),
                new("Light", "Secondary text on raised (--tx2 on --bg2)", LightTokens["--tx2"], LightTokens["--bg2"], 4.5),
                new("Light", "Primary button text (--ink on --gold)", LightTokens["--ink"], LightTokens["--gold"], 4.5),
                new("Light", "Gold chip (--gtx on --gbg)", LightTokens["--gtx"], LightTokens["--gbg"], 4.5),
                new("Light", "OK chip (--mint on --mbg)", LightTokens["--mint"], LightTokens["--mbg"], 4.5),
                new("Light", "Info chip (--blue on --bbg)", LightTokens["--blue"], LightTokens["--bbg"], 4.5),
                new("Light", "Warning chip (--amb on --abg)", LightTokens["--amb"], LightTokens["--abg"], 4.5),
                new("Light", "Danger chip (--red on --rbg)", LightTokens["--red"], LightTokens["--rbg"], 4.5),
                new("Light", "Rail text (--railtx on --rail)", LightTokens["--railtx"], LightTokens["--rail"], 4.5),
            };
        }

        public static double ContrastRatio(string hex1, string hex2)
        {
            double l1 = RelativeLuminance(hex1);
            double l2 = RelativeLuminance(hex2);
            double lighter = Math.Max(l1, l2);
            double darker = Math.Min(l1, l2);
            return (lighter + 0.05) / (darker + 0.05);
        }

        public static double RelativeLuminance(string hex)
        {
            string h = hex.Trim().TrimStart('#');
            if (h.Length != 6) throw new ArgumentException($"Invalid 6-digit hex color: {hex}");

            double r = Linearize(int.Parse(h.Substring(0, 2), NumberStyles.HexNumber) / 255.0);
            double g = Linearize(int.Parse(h.Substring(2, 2), NumberStyles.HexNumber) / 255.0);
            double b = Linearize(int.Parse(h.Substring(4, 2), NumberStyles.HexNumber) / 255.0);

            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        private static double Linearize(double c) =>
            c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }
}
