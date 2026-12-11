using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using NzbDrone.Core.Books.Calibre;

namespace NzbDrone.Core.MediaFiles.ContentLanguage
{
    // Detects the language a book file is actually written in, from its content rather than
    // from release names or catalogue metadata. Detection is deliberately conservative: it only
    // returns a language when one clearly dominates, and returns null for anything unclear
    // (short texts, mixed content, DRM, unsupported formats) so callers never reject on a guess.
    public static class ContentLanguageDetector
    {
        // A language is only reported when it has at least this many stop-word hits...
        public const int MinimumHits = 50;

        // ...and at least this many times more hits than the runner-up language.
        public const double DominanceFactor = 2.0;

        private const int MaxContentDocuments = 5;
        private const int MaxMobiTextRecords = 12;
        internal const int MaxSampleChars = 200_000;

        private static readonly Regex MarkupRegex = new Regex("<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex WordRegex = new Regex(@"[\p{L}]+", RegexOptions.Compiled);
        private static readonly Regex RootfileRegex = new Regex(@"full-path\s*=\s*""([^""]+)""", RegexOptions.Compiled);
        private const string DublinCoreNamespace = "http://purl.org/dc/elements/1.1/";

        // High-frequency function words per language (ISO 639-2/T codes as used by metadata profiles).
        private static readonly Dictionary<string, HashSet<string>> StopWords = new Dictionary<string, HashSet<string>>
        {
            ["deu"] = Set("und der die das nicht sie ich mit sich war ein auf ist zu es"),
            ["eng"] = Set("the and was that his her with she you had not for is to it"),
            ["nld"] = Set("het een van niet ik dat zijn met zij maar haar wat naar hij ook"),
            ["fra"] = Set("les des est pas que une dans elle qui pour sur avec mais il je"),
            ["spa"] = Set("que los las una por con para pero como más sus del ella él yo"),
            ["ita"] = Set("che non una per della con sono gli nel anche come suo lei era ma"),
            ["swe"] = Set("och att det som inte hon för med var han jag på till av om"),
            ["dan"] = Set("og det at ikke hun han med var jeg til som på af en den"),
        };

        // MOBI header locale (low byte of the Windows LCID) to ISO 639-2/T.
        private static readonly Dictionary<int, string> MobiLocales = new Dictionary<int, string>
        {
            [0x07] = "deu", [0x09] = "eng", [0x13] = "nld", [0x0C] = "fra",
            [0x0A] = "spa", [0x10] = "ita", [0x1D] = "swe", [0x06] = "dan",
        };

        private static readonly string[] EpubExtensions = { ".epub", ".kepub" };
        private static readonly string[] MobiExtensions = { ".mobi", ".azw3", ".azw" };

        public static IReadOnlyCollection<string> SupportedLanguages => StopWords.Keys;

        /// <summary>
        /// Detects the content language of a book file. Ebooks are sampled from their text; audio
        /// files fall back to an explicit language tag. Returns an ISO 639-2/T code or null if unsure.
        /// </summary>
        public static string Detect(string path, IReadOnlyDictionary<string, List<string>> tags = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var extension = Path.GetExtension(path).ToLowerInvariant();

            try
            {
                if (EpubExtensions.Contains(extension))
                {
                    using var stream = File.OpenRead(path);
                    return DetectEpub(stream);
                }

                if (MobiExtensions.Contains(extension))
                {
                    return DetectMobi(File.ReadAllBytes(path));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException || ex is IndexOutOfRangeException)
            {
                return null;
            }

            return DetectFromTags(tags);
        }

        public static string DetectEpub(Stream epub)
        {
            using var zip = new ZipArchive(epub, ZipArchiveMode.Read, leaveOpen: true);

            var documents = zip.Entries
                .Where(e => e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                            e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                            e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Length)
                .Take(MaxContentDocuments);

            var sample = new StringBuilder();
            foreach (var entry in documents)
            {
                // Read at most the remaining sample budget so a huge (highly compressed) chapter
                // is never decompressed into memory as a whole.
                var raw = ReadBounded(entry, MaxSampleChars - sample.Length);
                sample.Append(MarkupRegex.Replace(raw, " ")).Append(' ');
                if (sample.Length >= MaxSampleChars)
                {
                    break;
                }
            }

            var detected = Classify(sample.ToString(), out var insufficientText);

            // The package language is only a secondary signal: used when there is too little text
            // to classify (e.g. image-only or DRM content), never to overrule mixed-language text.
            return detected ?? (insufficientText ? ReadEpubPackageLanguage(zip) : null);
        }

        private static string ReadBounded(ZipArchiveEntry entry, int maxChars)
        {
            if (maxChars <= 0)
            {
                return string.Empty;
            }

            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var buffer = new char[maxChars];
            var read = 0;
            int count;
            while (read < maxChars && (count = reader.Read(buffer, read, maxChars - read)) > 0)
            {
                read += count;
            }

            return new string(buffer, 0, read);
        }

        private static string ReadEpubPackageLanguage(ZipArchive zip)
        {
            var container = zip.GetEntry("META-INF/container.xml");
            if (container == null)
            {
                return null;
            }

            var rootfile = RootfileRegex.Match(ReadBounded(container, 16_384));
            var package = rootfile.Success ? zip.GetEntry(rootfile.Groups[1].Value) : null;
            if (package == null)
            {
                return null;
            }

            var languages = new HashSet<string>();
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            try
            {
                // Match Dublin Core language elements by namespace, whatever prefix the package uses.
                using var reader = XmlReader.Create(new StringReader(ReadBounded(package, 262_144)), settings);
                while (!reader.EOF)
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "language" &&
                        reader.NamespaceURI == DublinCoreNamespace)
                    {
                        // Reading the content already moves to the next node.
                        var language = reader.ReadElementContentAsString().Trim().CanonicalizeLanguage();
                        if (language != null)
                        {
                            languages.Add(language);
                        }
                    }
                    else
                    {
                        reader.Read();
                    }
                }
            }
            catch (XmlException)
            {
                return null;
            }

            return languages.Count == 1 ? languages.Single() : null;
        }

        public static string DetectMobi(byte[] raw)
        {
            if (raw == null || raw.Length < 86)
            {
                return null;
            }

            var recordCount = ReadUInt16(raw, 76);
            if (recordCount < 2 || raw.Length < 78 + (8 * recordCount))
            {
                return null;
            }

            var offsets = new int[recordCount + 1];
            for (var i = 0; i < recordCount; i++)
            {
                offsets[i] = (int)ReadUInt32(raw, 78 + (8 * i));
            }

            offsets[recordCount] = raw.Length;

            var record0 = Slice(raw, offsets[0], offsets[1]);
            if (record0.Length < 16)
            {
                return null;
            }

            var compression = ReadUInt16(record0, 0);
            var textRecords = ReadUInt16(record0, 8);

            // Encrypted (DRM) content can't be sampled, and its locale alone is no evidence.
            if (ReadUInt16(record0, 12) != 0)
            {
                return null;
            }

            var isMobi = record0.Length >= 0x60 && Encoding.ASCII.GetString(record0, 16, 4) == "MOBI";

            // 1 = uncompressed, 2 = PalmDOC. HUFF/CDIC (17480) is not sampled; the locale is used instead.
            var insufficientText = true;
            if (compression == 1 || compression == 2)
            {
                var text = new List<byte>();
                for (var i = 1; i <= Math.Min(textRecords, MaxMobiTextRecords) && i < recordCount; i++)
                {
                    var record = Slice(raw, offsets[i], offsets[i + 1]);
                    text.AddRange(compression == 1 ? record : DecompressPalmDoc(record));
                }

                var bytes = text.ToArray();

                // Use the declared text encoding (65001 = UTF-8, 1252 = Windows-1252, whose letters match
                // Latin-1). Without one, Latin-1 is only tried when UTF-8 yields too little text, so a
                // mis-decoding can never turn mixed text into a confident result.
                var declared = isMobi ? ReadUInt32(record0, 28) : 0;
                var encodings = declared == 65001 ? new[] { Encoding.UTF8 }
                    : declared == 1252 ? new[] { Encoding.Latin1 }
                    : new[] { Encoding.UTF8, Encoding.Latin1 };
                foreach (var encoding in encodings)
                {
                    var detected = Classify(MarkupRegex.Replace(encoding.GetString(bytes), " "), out insufficientText);
                    if (detected != null || !insufficientText)
                    {
                        return detected;
                    }
                }
            }

            // Like the EPUB package language, the header locale only helps when there is too little
            // text; it never overrules text that is mixed.
            if (insufficientText && isMobi)
            {
                var locale = (int)(ReadUInt32(record0, 0x5C) & 0xFF);
                if (MobiLocales.TryGetValue(locale, out var language))
                {
                    return language;
                }
            }

            return null;
        }

        public static string DetectText(string text) => Classify(text, out _);

        private static string Classify(string text, out bool insufficientText)
        {
            insufficientText = true;
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var scores = StopWords.Keys.ToDictionary(k => k, _ => 0);
            foreach (Match match in WordRegex.Matches(text.ToLowerInvariant()))
            {
                foreach (var (language, words) in StopWords)
                {
                    if (words.Contains(match.Value))
                    {
                        scores[language]++;
                    }
                }
            }

            var ranked = scores.OrderByDescending(s => s.Value).ToList();
            var best = ranked[0];
            var runnerUp = ranked[1].Value;

            insufficientText = best.Value < MinimumHits;
            if (insufficientText || best.Value < DominanceFactor * Math.Max(runnerUp, 1))
            {
                return null;
            }

            return best.Key;
        }

        public static string DetectFromTags(IReadOnlyDictionary<string, List<string>> tags)
        {
            if (tags == null)
            {
                return null;
            }

            // Collect every language tag (e.g. ID3 TLAN and TXXX:LANGUAGE) before deciding, so
            // conflicting tags never count as evidence. Only one unambiguous language counts.
            var languages = tags
                .Where(t => t.Key.Equals("language", StringComparison.OrdinalIgnoreCase) ||
                            t.Key.EndsWith(":TLAN", StringComparison.OrdinalIgnoreCase) ||
                            t.Key.EndsWith(":LANGUAGE", StringComparison.OrdinalIgnoreCase))
                .SelectMany(t => t.Value ?? new List<string>())
                .SelectMany(v => (v ?? string.Empty).Split(new[] { ';', ',', '/' }, StringSplitOptions.RemoveEmptyEntries))
                .Select(v => v.Trim().CanonicalizeLanguage())
                .Where(v => v != null)
                .Distinct()
                .ToList();

            return languages.Count == 1 ? languages[0] : null;
        }

        internal static byte[] DecompressPalmDoc(byte[] data)
        {
            var output = new List<byte>(data.Length * 2);
            var i = 0;
            while (i < data.Length)
            {
                var c = data[i++];
                if (c == 0 || (c >= 0x09 && c <= 0x7F))
                {
                    output.Add(c);
                }
                else if (c >= 0x01 && c <= 0x08)
                {
                    for (var j = 0; j < c && i < data.Length; j++)
                    {
                        output.Add(data[i++]);
                    }
                }
                else if (c >= 0x80 && c <= 0xBF)
                {
                    if (i >= data.Length)
                    {
                        break;
                    }

                    var value = ((c << 8) | data[i++]) & 0x3FFF;
                    var distance = value >> 3;
                    var length = (value & 7) + 3;
                    for (var j = 0; j < length; j++)
                    {
                        if (distance == 0 || distance > output.Count)
                        {
                            break;
                        }

                        output.Add(output[output.Count - distance]);
                    }
                }
                else
                {
                    output.Add((byte)' ');
                    output.Add((byte)(c ^ 0x80));
                }
            }

            return output.ToArray();
        }

        private static HashSet<string> Set(string words) =>
            new HashSet<string>(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

        private static byte[] Slice(byte[] raw, int start, int end)
        {
            start = Math.Clamp(start, 0, raw.Length);
            end = Math.Clamp(end, start, raw.Length);
            return raw.AsSpan(start, end - start).ToArray();
        }

        private static int ReadUInt16(byte[] data, int offset) => (data[offset] << 8) | data[offset + 1];

        private static uint ReadUInt32(byte[] data, int offset) =>
            (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
    }
}
