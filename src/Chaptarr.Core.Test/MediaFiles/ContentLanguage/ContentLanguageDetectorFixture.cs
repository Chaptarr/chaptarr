using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.ContentLanguage;

namespace Chaptarr.Core.Test.MediaFiles.ContentLanguage
{
    [TestFixture]
    public class ContentLanguageDetectorFixture
    {
        internal const string German = "Sie sah ihn an und sagte, dass sie nicht mit ihm gehen wollte. Es war ein langer Tag, und die Nacht war kalt. Ich weiß nicht, was er auf dem Weg zu ihr gedacht hat. ";
        internal const string English = "She looked at him and said that she did not want to go with him. It was a long day, and the night was cold. You had no idea what he was thinking for the rest of the way to her. ";
        internal const string French = "Elle le regarda et dit qu'elle ne voulait pas partir avec lui. Les jours dans la ville sont longs, mais il pense que la nuit est pour les amis qui sont sur la route avec elle. ";

        [TestCase(German, "deu")]
        [TestCase(English, "eng")]
        [TestCase(French, "fra")]
        public void detects_language_of_epub_text(string paragraph, string expected)
        {
            using var epub = Epub(Repeat(paragraph, 30));
            Assert.That(ContentLanguageDetector.DetectEpub(epub), Is.EqualTo(expected));
        }

        [Test]
        public void short_text_is_not_classified()
        {
            using var epub = Epub(German);
            Assert.That(ContentLanguageDetector.DetectEpub(epub), Is.Null);
        }

        [Test]
        public void evenly_mixed_text_is_not_classified()
        {
            Assert.That(ContentLanguageDetector.DetectText(Repeat(German + English, 20)), Is.Null);
        }

        [Test]
        public void markup_is_ignored()
        {
            var markup = string.Concat(Enumerable.Repeat("<p class=\"the and was that with\">" + German + "</p>", 30));
            using var epub = Epub(markup);
            Assert.That(ContentLanguageDetector.DetectEpub(epub), Is.EqualTo("deu"));
        }

        [TestCase(1, "deu")]
        [TestCase(2, "deu")]
        public void detects_language_of_mobi_text(int compression, string expected)
        {
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi(Repeat(German, 30), compression, locale: 0x09)), Is.EqualTo(expected));
        }

        [Test]
        public void falls_back_to_mobi_locale_when_text_is_unclear()
        {
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi("x", 1, locale: 0x07)), Is.EqualTo("deu"));
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi("x", 1, locale: 0x99)), Is.Null);
        }

        [Test]
        public void mobi_alternate_decoding_does_not_classify_mixed_utf8_text()
        {
            var mixed = Repeat("the and was that his her with she you ", 10) + Repeat("för på och att det ", 10);
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi(mixed, 1, locale: 0x09)), Is.Null);
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi(mixed, 1, locale: 0x09, textEncoding: 65001)), Is.Null);
        }

        [Test]
        public void mobi_declared_windows_1252_text_is_decoded()
        {
            var swedish = Repeat("Hon sa att det inte var för sent och han gick med henne till huset på kvällen. ", 30);
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi(swedish, 1, locale: 0, textEncoding: 1252, writeAs: Encoding.Latin1)), Is.EqualTo("swe"));
        }

        [Test]
        public void encrypted_mobi_is_not_classified()
        {
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi("x", 1, locale: 0x07, encryption: 2)), Is.Null);
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi(Repeat(English, 30), 1, locale: 0x07, encryption: 2)), Is.Null);
        }

        [Test]
        public void mobi_locale_does_not_classify_mixed_text()
        {
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi(Repeat(German + English, 20), 1, locale: 0x07)), Is.Null);
            Assert.That(ContentLanguageDetector.DetectMobi(Mobi(Repeat(English, 30), 1, locale: 0x07)), Is.EqualTo("eng"), "text wins over the locale");
        }

        [Test]
        public void malformed_mobi_is_not_classified()
        {
            Assert.That(ContentLanguageDetector.DetectMobi(new byte[20]), Is.Null);
            Assert.That(ContentLanguageDetector.DetectMobi(null), Is.Null);
        }

        [Test]
        public void palmdoc_back_references_are_expanded()
        {
            // "abcabc": literals a,b,c followed by a distance-3/length-3 back reference.
            var compressed = new byte[] { (byte)'a', (byte)'b', (byte)'c', 0x80, 0x18 };
            Assert.That(Encoding.ASCII.GetString(ContentLanguageDetector.DecompressPalmDoc(compressed)), Is.EqualTo("abcabc"));
        }

        [Test]
        public void huge_chapter_is_sampled_not_read_whole()
        {
            // English fills the sample budget; the German rest would dominate a whole-chapter read.
            var englishPrefix = Repeat(English, (ContentLanguageDetector.MaxSampleChars / English.Length) + 10);
            using var epub = Epub(englishPrefix + Repeat(German, 25_000));
            Assert.That(ContentLanguageDetector.DetectEpub(epub), Is.EqualTo("eng"));
        }

        [Test]
        public void package_language_is_used_when_text_is_too_short()
        {
            using var epub = Epub(German, "de-DE");
            Assert.That(ContentLanguageDetector.DetectEpub(epub), Is.EqualTo("deu"));
        }

        [Test]
        public void package_language_does_not_overrule_text()
        {
            using (var epub = Epub(Repeat(German, 30), "en"))
            {
                Assert.That(ContentLanguageDetector.DetectEpub(epub), Is.EqualTo("deu"));
            }

            using (var mixed = Epub(Repeat(German + English, 20), "en"))
            {
                Assert.That(ContentLanguageDetector.DetectEpub(mixed), Is.Null, "mixed text stays unclear");
            }
        }

        [Test]
        public void conflicting_package_languages_are_ignored()
        {
            using var epub = Epub(German, "de", "en");
            Assert.That(ContentLanguageDetector.DetectEpub(epub), Is.Null);
        }

        [Test]
        public void package_languages_are_matched_by_namespace_not_prefix()
        {
            using (var conflicting = EpubWithPackage(German,
                "<package xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:d=\"http://purl.org/dc/elements/1.1/\"><metadata><dc:language>de</dc:language><d:language>en</d:language></metadata></package>"))
            {
                Assert.That(ContentLanguageDetector.DetectEpub(conflicting), Is.Null);
            }

            using (var otherPrefix = EpubWithPackage(German,
                "<package xmlns:x=\"http://purl.org/dc/elements/1.1/\"><metadata><x:language>de</x:language><other:language xmlns:other=\"urn:other\">en</other:language></metadata></package>"))
            {
                Assert.That(ContentLanguageDetector.DetectEpub(otherPrefix), Is.EqualTo("deu"));
            }

            using (var malformed = EpubWithPackage(German, "<package><dc:language>de</dc:language>"))
            {
                Assert.That(ContentLanguageDetector.DetectEpub(malformed), Is.Null);
            }
        }

        [TestCase("language", "de", "deu")]
        [TestCase("language", "German", "deu")]
        [TestCase("ID3v2:TLAN", "eng", "eng")]
        [TestCase("XIPH:LANGUAGE", "fre", "fra")]
        public void reads_language_from_tags(string key, string value, string expected)
        {
            var tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { [key] = new List<string> { value } };
            Assert.That(ContentLanguageDetector.DetectFromTags(tags), Is.EqualTo(expected));
        }

        [Test]
        public void ambiguous_or_missing_tags_are_not_classified()
        {
            var both = new Dictionary<string, List<string>> { ["language"] = new List<string> { "de; en" } };
            Assert.That(ContentLanguageDetector.DetectFromTags(both), Is.Null);
            Assert.That(ContentLanguageDetector.DetectFromTags(new Dictionary<string, List<string>> { ["title"] = new List<string> { "x" } }), Is.Null);
            Assert.That(ContentLanguageDetector.DetectFromTags(null), Is.Null);
        }

        [Test]
        public void conflicting_tags_across_keys_are_not_classified()
        {
            var tags = new Dictionary<string, List<string>>
            {
                ["ID3v2:TLAN"] = new List<string> { "deu" },
                ["ID3v2:TXXX:LANGUAGE"] = new List<string> { "eng" },
            };
            Assert.That(ContentLanguageDetector.DetectFromTags(tags), Is.Null);

            tags["ID3v2:TXXX:LANGUAGE"] = new List<string> { "German" };
            Assert.That(ContentLanguageDetector.DetectFromTags(tags), Is.EqualTo("deu"), "agreeing tags still count");
        }

        [Test]
        public void unreadable_files_are_not_classified()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".epub");
            File.WriteAllText(path, "not a zip archive");
            try
            {
                Assert.That(ContentLanguageDetector.Detect(path), Is.Null);
            }
            finally
            {
                File.Delete(path);
            }
        }

        internal static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

        internal static MemoryStream Epub(string bodyText, params string[] packageLanguages)
        {
            var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write(zip, "mimetype", "application/epub+zip");
                Write(zip, "OEBPS/chapter1.xhtml", $"<html><body><p>{bodyText}</p></body></html>");
                if (packageLanguages.Length > 0)
                {
                    var languages = string.Concat(packageLanguages.Select(l => $"<dc:language>{l}</dc:language>"));
                    WritePackage(zip, $"<package xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><metadata>{languages}</metadata></package>");
                }
            }

            stream.Position = 0;
            return stream;
        }

        private static MemoryStream EpubWithPackage(string bodyText, string package)
        {
            var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                Write(zip, "OEBPS/chapter1.xhtml", $"<html><body><p>{bodyText}</p></body></html>");
                WritePackage(zip, package);
            }

            stream.Position = 0;
            return stream;
        }

        private static void WritePackage(ZipArchive zip, string package)
        {
            Write(zip, "META-INF/container.xml", "<container><rootfiles><rootfile full-path=\"OEBPS/content.opf\"/></rootfiles></container>");
            Write(zip, "OEBPS/content.opf", package);
        }

        internal static byte[] Mobi(string text, int compression, int locale, uint textEncoding = 0, int encryption = 0, Encoding writeAs = null)
        {
            // Plain ASCII bytes are valid both uncompressed and as PalmDOC literals.
            var record1 = (writeAs ?? Encoding.UTF8).GetBytes(text);

            var record0 = new byte[0x60];
            WriteUInt16(record0, 0, compression);
            WriteUInt16(record0, 8, 1);
            WriteUInt16(record0, 12, encryption);
            Encoding.ASCII.GetBytes("MOBI").CopyTo(record0, 16);
            WriteUInt32(record0, 28, textEncoding);
            WriteUInt32(record0, 0x5C, (uint)locale);

            const int headerLength = 78 + (8 * 2) + 2;
            var raw = new byte[headerLength + record0.Length + record1.Length];
            WriteUInt16(raw, 76, 2);
            WriteUInt32(raw, 78, headerLength);
            WriteUInt32(raw, 86, (uint)(headerLength + record0.Length));
            record0.CopyTo(raw, headerLength);
            record1.CopyTo(raw, headerLength + record0.Length);
            return raw;
        }

        private static void Write(ZipArchive zip, string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
            writer.Write(text);
        }

        private static void WriteUInt16(byte[] data, int offset, int value)
        {
            data[offset] = (byte)(value >> 8);
            data[offset + 1] = (byte)value;
        }

        private static void WriteUInt32(byte[] data, int offset, uint value)
        {
            data[offset] = (byte)(value >> 24);
            data[offset + 1] = (byte)(value >> 16);
            data[offset + 2] = (byte)(value >> 8);
            data[offset + 3] = (byte)value;
        }
    }
}
