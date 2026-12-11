using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Utilities;

namespace NzbDrone.Core.Books
{
    public static class BookTitleDisplay
    {
        // The class prefix keeps symbols and numbers contiguous across every sort.
        // Only quotation marks, opening brackets and inverted punctuation are ignored at the front.
        public static string GetFilingTitle(string title)
        {
            var text = (title ?? string.Empty).Trim();
            var offset = 0;
            Rune last = default;
            foreach (var rune in text.EnumerateRunes())
            {
                if (!Rune.IsWhiteSpace(rune) && rune.Value is not ('"' or '\'' or '¿' or '¡') &&
                    Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OpenPunctuation))
                {
                    break;
                }

                last = rune;
                offset += rune.Utf16SequenceLength;
            }

            if (offset == text.Length)
            {
                return "0" + (last.Value == 0 ? "#" : last.ToString());
            }

            var remainder = text[offset..];
            var first = remainder.EnumerateRunes().First();
            if (!Rune.IsLetterOrDigit(first) && !Rune.IsNumber(first))
            {
                return "0" + first + UnicodeComparisonNormalizer.NormalizeKey(remainder[first.Utf16SequenceLength..]);
            }

            var key = UnicodeComparisonNormalizer.NormalizeKey(remainder);
            if (key.Length == 0) key = first.ToString();
            return (Rune.IsNumber(key.EnumerateRunes().First()) ? "1" : "2") + key;
        }

        public static string GetFilingBucket(string key)
        {
            if (string.IsNullOrEmpty(key) || key[0] == '0') return "#";
            if (key[0] == '1') return "0-9";
            return key.Length > 1 ? Rune.ToUpperInvariant(key[1..].EnumerateRunes().First()).ToString() : "#";
        }

        public static string GetTitle(string bookTitle, string monitoredEditionTitle, IEnumerable<string> seriesLabels)
        {
            var title = monitoredEditionTitle ?? bookTitle ?? string.Empty;
            foreach (var label in seriesLabels)
            {
                title = StripDuplicatedSeriesSuffix(title, label);
            }

            return title;
        }

        private static string StripDuplicatedSeriesSuffix(string title, string seriesTitle)
        {
            title ??= string.Empty;
            title = title.Trim();

            if (title.Length == 0 || string.IsNullOrWhiteSpace(seriesTitle))
            {
                return title;
            }

            var match = Regex.Match(title, @"^(?<base>.*?)(?:\s*\((?<suffix>[^()]*)\))$");
            if (!match.Success)
            {
                return title;
            }

            var suffix = match.Groups["suffix"].Value;
            if (!SuffixMatchesSeriesTitle(suffix, seriesTitle))
            {
                return title;
            }

            return match.Groups["base"].Value.TrimEnd();
        }

        private static bool SuffixMatchesSeriesTitle(string suffix, string seriesTitle)
        {
            if (suffix.IsNullOrWhiteSpace() || seriesTitle.IsNullOrWhiteSpace())
            {
                return false;
            }

            if (!suffix.Contains('#'))
            {
                return false;
            }

            return NormalizeSeriesSuffix(suffix) == NormalizeSeriesSuffix(seriesTitle);
        }

        private static string NormalizeSeriesSuffix(string value)
        {
            var normalized = value.ToLowerInvariant();
            normalized = Regex.Replace(normalized, @"[^\p{L}\p{N}#]+", " ");
            normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
            normalized = Regex.Replace(normalized, @"\s+#", " #");
            return normalized;
        }
    }
}
