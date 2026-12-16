using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NzbDrone.Core.MediaFiles
{
    /// <summary>
    /// Canonical tag exclusion policy.
    ///
    /// This class intentionally separates:
    /// - extraction cleanup noise: synthetic keys that should never be persisted from raw extraction
    /// - matching exclusion: tags that may be stored/displayed but should never participate in matching
    ///
    /// Keep this as the single shared policy surface so matching, V5 payloads, and extraction
    /// can converge on the same rules over time.
    /// </summary>
    public static class TagExclusionPolicy
    {
        // These are container housekeeping, diagnostics or encoded artwork, never book text.
        private static readonly HashSet<string> ExtractionNoiseKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            // Account and purchase data are private.
            "MP4:apID", "MP4:ownr", "MP4:purd", "MP4:akID", "MP4:sfID",
            "MP4:AACR",
            "__UNSUPPORTED__", "__FORMAT__", "__INTERNAL",
            "major_brand", "minor_version", "compatible_brands", "creation_time", "handler_name", "vendor_id",
            "ENCODEDBY", "ENCODED_BY", "ENCODED-BY", "ENCODER", "ENCODING", "TENC", "©too", "©enc",
            "ENCODERSETTINGS", "ENCODER_SETTINGS", "WM/EncodedBy", "WM/EncodingSettings",
            "covr", "APIC", "cover", "artwork", "picture", "METADATA_BLOCK_PICTURE", "COVERART", "COVERARTMIME"
        };

        private static readonly HashSet<string> MatchingExclusionTagKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "RiffInfo:ICMT", "RiffInfo:IGNR", "RiffInfo:ICOP", "RiffInfo:ISFT", "RiffInfo:ILNG",

            // Path-derived — users may have legacy-bad folder/file names
            "path", "folder", "pathcomponents", "filename",

            // Series/subtitle — often collection metadata and can cause false positives
            "series", "series-part", "subtitle", "calibre:series_index", "series_index", "MP4:SRNM", "MP4:SRSQ", "MP4:SRLK", TagExtraction.AppleTagFields.TonePartKey,

            // Duration — used for tie-breaking, not token search
            "duration", "runtime", "length", "totalduration", "total_time",
            "TLEN", "TLEN_MS", "ID3v2:TLEN",

            // Genre — "Fantasy", "Romance" etc. cause false evidence matches
            "genre", "genres", "subjects", "EPUB:subject", "se:subject", "XMP:dc:subject", "TCON", "©gen", "WM/Genre", "WM/GenreID",

            // Language — "English", "en" never useful for matching
            "language", "MP4:LANG", "WM/Language", "TLAN",

            // Writing mode / contributor backup
            "primary-writing-mode", "contributor_bkp",

            // Calibre library timestamps and EPUB revisions stay visible in file details.
            "calibre:timestamp", "XMP:calibre:timestamp", "dcterms:modified", "date_modification",

            // Copyright/rights boilerplate — legal text frequently names unrelated authors,
            // series, publishers, and years. Keep it stored for display, never as match evidence.
            "copyright", "rights", "TCOP", "©cpy", "cprt",

            // Encoding / tool markers that should not imply "real book metadata"
            "TOOL", "SOFTWARE",

            // Common audio-only quality tags that should not imply "real book metadata"
            "REPLAYGAIN_TRACK_GAIN", "REPLAYGAIN_TRACK_PEAK",
            "REPLAYGAIN_ALBUM_GAIN", "REPLAYGAIN_ALBUM_PEAK",

            // Comment-like fields that should never influence matching
            "©cmt", "desc", "©des", "COMM", "comment", "description", "lyr", "©lyr", "USLT",
            "comments", "long-description", "lyrics", "ldes", "synopsis", "WM/Description", "WM/Lyrics", "WM/SubTitle",
            "WM/Copyright", "EXTH:subject", "PDF:subject", "EXTH:review", "belongs-to-collection", "group-position"
        };

        // Older TagLib reads invented these exact strings for undecoded ID3 frames.
        // The same text in a title or a custom field is genuine metadata.
        public static bool IsLegacyId3Placeholder(string key, string value)
        {
            return value switch
            {
                "[Binary Data]" => key?.StartsWith("ID3v2:BIN:", StringComparison.OrdinalIgnoreCase) == true ||
                                   key?.StartsWith("ID3v2:UFID:", StringComparison.OrdinalIgnoreCase) == true,
                "[Unknown Frame]" => key?.Length == "ID3v2:XXXX".Length &&
                                     key.StartsWith("ID3v2:", StringComparison.OrdinalIgnoreCase) &&
                                     !key.StartsWith("ID3v2:T", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        public static Dictionary<string, List<string>> WithoutLegacyId3Placeholders(Dictionary<string, List<string>> tags)
        {
            if (tags == null) return null;

            Dictionary<string, List<string>> clean = null;
            foreach (var (key, values) in tags)
            {
                if (values == null || !key.StartsWith("ID3v2:", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var value in values)
                {
                    if (!IsLegacyId3Placeholder(key, value)) continue;

                    clean ??= new Dictionary<string, List<string>>(tags, tags.Comparer);
                    var kept = values.FindAll(item => item != value);
                    if (kept.Count == 0) clean.Remove(key);
                    else clean[key] = kept;
                    break;
                }
            }

            return clean ?? tags;
        }

        private static readonly Regex ChapterKey = new("^(?:CHAPTER[0-9]+(?:NAME|URL)?|CUESHEET)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        internal static bool IsChapterKey(string key) => ChapterKey.IsMatch(key);

        // These compound fields can mix book facts with user-defined column names, notes and settings.
        internal static bool IsPrivateMetadata(string key) =>
            key.Equals("MP4:JSON", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("calibre:user_metadata", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("calibre:user_metadata:", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("calibre:user_categories", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("calibre:author_link_map", StringComparison.OrdinalIgnoreCase);

        internal static IEnumerable<string> ReportableExclusions(IEnumerable<string> keys) =>
            keys.Where(key => !string.IsNullOrWhiteSpace(key) && !IsPrivateMetadata(key) && IsExcludedFromMatching(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase);

        public static bool IsExcludedFromMatching(string key)
        {
            if (IsExtractionNoiseKey(key) || Matches(MatchingExclusionTagKeys, key))
            {
                return true;
            }

            if (IsPrivateMetadata(key)) return true;

            if (key.StartsWith("XIPH:", StringComparison.OrdinalIgnoreCase) && IsChapterKey(key[5..]))
                return true;

            // TagLibSharpExtractor emits ID3v2 comments/lyrics as "ID3v2:COMM:<desc>" / "ID3v2:USLT:<desc>"
            if (key.StartsWith("ID3v2:COMM:", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ID3v2:USLT:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Container-prefixed MP4 comment/lyrics boxes (e.g., "MP4:©cmtFoo")
            if (key.StartsWith("MP4:\u00a9cmt", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MP4:\u00a9des", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MP4:\u00a9lyr", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsExtractionNoiseKey(string key) =>
            string.IsNullOrWhiteSpace(key) || Matches(ExtractionNoiseKeys, key);

        private static bool Matches(HashSet<string> keys, string key)
        {
            var separator = key.LastIndexOf(':');
            return keys.Contains(key) || (separator >= 0 && keys.Contains(key[(separator + 1)..]));
        }

        internal static void Clean(Dictionary<string, List<string>> tags)
        {
            if (tags == null) return;
            foreach (var (key, values) in tags)
            {
                values?.RemoveAll(string.IsNullOrWhiteSpace);
                if (IsExtractionNoiseKey(key) || values == null || values.Count == 0) tags.Remove(key);
            }
        }
    }
}
