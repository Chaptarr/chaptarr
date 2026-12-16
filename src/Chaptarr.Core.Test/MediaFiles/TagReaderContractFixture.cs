using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles.TagExtraction;

namespace Chaptarr.Core.Test.MediaFiles
{
    [TestFixture]
    [NonParallelizable]
    public class TagReaderContractFixture
    {
        public static IEnumerable<TestCaseData> ContainerAliases()
        {
            var aliases = (IReadOnlyDictionary<string, IReadOnlyList<string>>)typeof(TagCanonicalizer)
                .GetField("CanonicalAliasSources", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            // This table also records ebook/external lineage; AddCanonicalKeys generates container aliases.
            foreach (var pair in aliases)
            {
                foreach (var source in pair.Value.Where(source => source.Contains(':')))
                {
                    var numberFrame = source == "ID3v2:TRCK" || source == "ID3v2:TPOS";
                    var raw = numberFrame ? "3/14" : "Alias contract value";
                    var expected = numberFrame ? (pair.Key.StartsWith("TOTAL", StringComparison.Ordinal) ? "14" : "3") : raw;
                    yield return new TestCaseData(pair.Key, source.Replace("*", "fixture"), raw, expected);
                }
            }
        }

        [TestCaseSource(nameof(ContainerAliases))]
        public void declared_container_alias_must_be_generated(string canonical, string source, string raw, string expected)
        {
            var tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { [source] = new() { raw } };
            TagCanonicalizer.AddCanonicalKeys(tags);
            Assert.That(tags.TryGetValue(canonical, out var values), Is.True, canonical + " from " + source);
            Assert.That(values, Does.Contain(expected));
        }

        public static IEnumerable<TestCaseData> GeneratedContainerSources()
        {
            // Read the generator's own inputs, independently of the provenance map.
            // Embed the build's source using the existing migration-source fixture convention.
            using var stream = typeof(TagReaderContractFixture).Assembly.GetManifestResourceStream("TagSources.TagCanonicalizer.cs");
            Assert.That(stream, Is.Not.Null, "Missing embedded TagCanonicalizer source: TagSources.TagCanonicalizer.cs");
            using var reader = new StreamReader(stream);
            var source = reader.ReadToEnd();
            source = source.Substring(source.IndexOf("public static void AddCanonicalKeys(", StringComparison.Ordinal));
            foreach (var key in Regex.Matches(source, "(?:\\bGet|\\bStartsWith)\\s*\\(\\s*\"([^\"]+)\"").Cast<Match>()
                .Select(match => match.Groups[1].Value)
                .Concat(Regex.Matches(source, "\"([^\"\r\n]*)\"").Cast<Match>().Select(match => match.Groups[1].Value).Where(key => key.Contains(':')))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                yield return new TestCaseData(key.EndsWith(":", StringComparison.Ordinal) ? key + "fixture" : key);
            }
        }

        [TestCaseSource(nameof(GeneratedContainerSources))]
        public void generated_container_aliases_must_have_declared_sources(string source)
        {
            var raw = source == "ID3v2:TRCK" || source == "ID3v2:TPOS" ? "3/14" : "Alias contract value";
            var original = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { [source] = new() { raw } };
            var tags = new Dictionary<string, List<string>>(original, StringComparer.OrdinalIgnoreCase);
            TagCanonicalizer.AddCanonicalKeys(tags);
            var generated = tags.Where(pair => pair.Key != source && pair.Value.Count > 0).ToList();
            Assert.That(generated, Is.Not.Empty, "Generator source is no longer exercised: " + source);
            foreach (var pair in generated)
            {
                // Numeric-pair transformations are checked by the forward test; here verify lineage.
                Assert.That(TagCanonicalizer.IsCanonicalAliasBackedByRawSource(pair.Key, raw, original), Is.True,
                    pair.Key + " generated from undeclared source " + source);
            }
        }

        [Test]
        public void undecoded_id3_frames_supply_no_text_and_real_text_is_preserved()
        {
            var source = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "Audio", "silence.mp3");
            var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.mp3");
            File.Copy(source, path);
            try
            {
                using (var file = TagLib.File.Create(path))
                {
                    var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagLib.TagTypes.Id3v2, true);
                    id3.Title = "[Unknown Frame]";
                    id3.AddFrame(new TagLib.Id3v2.PrivateFrame("test", new TagLib.ByteVector(1, 2, 3)));
                    id3.AddFrame(new TagLib.Id3v2.UnknownFrame("ZZZZ", new TagLib.ByteVector(4, 5, 6)));
                    file.Save();
                }

                var original = File.ReadAllBytes(path);
                using var reopened = TagLib.File.Create(path);
                var frames = ((TagLib.Id3v2.Tag)reopened.GetTag(TagLib.TagTypes.Id3v2)).GetFrames();
                Assert.That(frames.Select(frame => frame.FrameId.ToString()), Is.SupersetOf(new[] { "PRIV", "ZZZZ" }));
                var tags = TagLibSharpExtractor.ExtractTags(reopened);
                Assert.That(tags["ID3v2:TIT2"], Is.EqualTo(new[] { "[Unknown Frame]" }));
                Assert.That(tags.Keys, Has.None.EqualTo("ID3v2:BIN:PRIV"));
                Assert.That(tags.Keys, Has.None.EqualTo("ID3v2:ZZZZ"));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestCase(".m4b", ".m4b", "MP4:----:reader.test:unlisted")]
        [TestCase(".m4b", ".mp4a", "MP4:----:reader.test:unlisted")]
        [TestCase(".m4b", ".alac", "MP4:----:reader.test:unlisted")]
        [TestCase(".flac", ".flac", "XIPH:unlisted")]
        [TestCase(".ogg", ".ogg", "XIPH:unlisted")]
        [TestCase(".ogg", ".vorbis", "XIPH:unlisted")]
        [TestCase(".opus", ".opus", "XIPH:unlisted")]
        [TestCase(".wv", ".wavpack", "APE:unlisted")]
        [TestCase(".wma", ".wma", "ASF:unlisted")]
        [TestCase(".wav", ".wav", "RiffInfo:IXCR")]
        public void unlisted_text_survives_alongside_a_standard_title(string source, string extension, string key)
        {
            var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}{source}");
            var renamed = Path.ChangeExtension(path, extension);
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "Audio", "silence" + source), path);
            try
            {
                using (var file = TagLib.File.Create(path))
                {
                    file.Tag.Title = "A title";
                    if (source == ".m4b")
                    {
                        var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagLib.TagTypes.Apple, true);
                        apple.SetData("@sti", new[]
                        {
                            new TagLib.Mpeg4.AppleDataBox(new TagLib.ByteVector("First"), 1),
                            new TagLib.Mpeg4.AppleDataBox(new TagLib.ByteVector("Second"), 1),
                            new TagLib.Mpeg4.AppleDataBox(new TagLib.ByteVector("Second"), 1)
                        });
                        apple.SetText("CDEK", "B089MCQJN6");
                        apple.SetText(new TagLib.ByteVector(0xa9, 110, 114, 116), "Christine Lakin");
                        apple.SetDashBox("reader.test", "unlisted", "Credit");
                        apple.SetDashBox("reader.test", "description", "Keep this for display");
                        apple.SetData("FAKE", new TagLib.ByteVector("Binary"), 13);
                    }
                    else if (source == ".wv")
                        ((TagLib.Ape.Tag)file.GetTag(TagLib.TagTypes.Ape, true)).SetValue("unlisted", "Credit");
                    else if (source == ".wma")
                    {
                        var asf = (TagLib.Asf.Tag)file.GetTag(TagLib.TagTypes.Asf, true);
                        asf.SetDescriptorString("Credit", "unlisted");
                        asf.MetadataLibraryObject.AddRecord(new TagLib.Asf.DescriptionRecord(0, 1, "Other", "Stream credit"));
                    }
                    else if (source == ".wav")
                    {
                        file.GetTag(TagLib.TagTypes.Id3v2, true).Title = "A title";
                        ((TagLib.Riff.InfoTag)file.GetTag(TagLib.TagTypes.RiffInfo, true)).SetValue("IXCR", "Credit");
                    }
                    else
                        ((TagLib.Ogg.XiphComment)file.GetTag(TagLib.TagTypes.Xiph, true)).SetField("unlisted", "Credit");
                    file.Save();
                }

                if (path != renamed) File.Move(path, renamed);
                var tags = new TagLibSharpExtractor().ExtractTags(renamed);
                Assert.That(tags[key], Is.EqualTo(new[] { "Credit" }));
                if (source == ".wma") Assert.That(tags["ASF:Other"], Is.EqualTo(new[] { "Stream credit" }));
                Assert.That(tags.Values.SelectMany(values => values), Does.Contain("A title"));
                if (source == ".m4b")
                {
                    Assert.That(tags["MP4:@sti"], Is.EqualTo(new[] { "First", "Second", "Second" }));
                    Assert.That(tags["MP4:©nrt"], Is.EqualTo(new[] { "Christine Lakin" }));
                    Assert.That(tags["MP4:CDEK"], Is.EqualTo(new[] { "B089MCQJN6" }));
                    Assert.That(tags["MP4:----:reader.test:description"], Is.EqualTo(new[] { "Keep this for display" }));
                    Assert.That(tags.ContainsKey("MP4:----"), Is.False);
                    Assert.That(tags.ContainsKey("MP4:FAKE"), Is.False);
                }
            }
            finally
            {
                File.Delete(renamed);
                if (path != renamed) File.Delete(path);
            }
        }

        [Test]
        public void a_malformed_file_is_reported_to_the_fallback_instead_of_becoming_tagless()
        {
            var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.m4b");
            try
            {
                File.WriteAllText(path, "Invalid MP4");
                Assert.Catch(() => new TagLibSharpExtractor().ExtractTags(path));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
