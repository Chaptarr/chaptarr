using System;
using System.Collections.Generic;
using System.Linq;
using TagLib;
using TagLib.Id3v2;
using TagLib.Mpeg4;

namespace NzbDrone.Core.MediaFiles.TagExtraction
{
    public class TagLibSharpExtractor : ITagExtractorWithDuration
    {
        internal static readonly TagTypes[] RiffTypes = { TagTypes.RiffInfo, TagTypes.MovieId };

        public bool IsAvailable => true; // Managed fallback
        public int Priority => 2;
        public string Name => "TagLibSharp";

        public Dictionary<string, List<string>> ExtractTags(string path)
        {
            using var file = Open(path, ReadStyle.None);
            return ExtractTags(file);
        }

        private static TagLib.File Open(string path, ReadStyle style)
        {
            // Chaptarr accepts more suffixes than TagLib registers for these containers.
            var mime = System.IO.Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".mp4a" or ".alac" => "taglib/m4a",
                ".vorbis" or ".opus" => "taglib/ogg",
                ".wavpack" => "taglib/wv",
                ".mp2" => "taglib/mp3",
                _ => null
            };
            return TagLib.File.Create(path, mime, style);
        }

        // Share container interpretation with callers that already hold the file open.
        public static Dictionary<string, List<string>> ExtractTags(TagLib.File file)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var types = file.TagTypesOnDisk;
            if (types.HasFlag(TagTypes.Id3v2) && file.GetTag(TagTypes.Id3v2) is TagLib.Id3v2.Tag id3)
            {
                foreach (var frame in id3.GetFrames())
                {
                    switch (frame)
                    {
                        case UserTextInformationFrame userText:
                            result.AddTags($"ID3v2:TXXX:{userText.Description}", userText.Text);
                            break;
                        case TextInformationFrame text:
                            result.AddTags($"ID3v2:{text.FrameId}", text.Text);
                            break;
                        case CommentsFrame comm:
                            result.AddTag($"ID3v2:COMM:{comm.Description}", comm.Text);
                            break;
                        case UnsynchronisedLyricsFrame uslt:
                            result.AddTag($"ID3v2:USLT:{uslt.Description}", uslt.Text);
                            break;
                        case UserUrlLinkFrame u:
                            result.AddTags($"ID3v2:WXXX:{u.Description}", u.Text);
                            break;
                        case UrlLinkFrame url2:
                            result.AddTags($"ID3v2:URL:{url2.FrameId}", url2.Text);
                            break;
                        case PopularimeterFrame popm:
                            result.AddTag("ID3v2:POPM", popm.Rating.ToString());
                            break;
                    }
                }
            }

            if (types.HasFlag(TagTypes.Id3v1) && file.GetTag(TagTypes.Id3v1) is TagLib.Id3v1.Tag legacy)
            {
                result.AddTag("ID3v1:TITLE", legacy.Title);
                result.AddTags("ID3v1:ARTIST", legacy.Performers);
                result.AddTag("ID3v1:ALBUM", legacy.Album);
                result.AddTag("ID3v1:COMMENT", legacy.Comment);
                result.AddTags("ID3v1:GENRE", legacy.Genres);
                if (legacy.Year != 0) result.AddTag("ID3v1:YEAR", legacy.Year.ToString());
                if (legacy.Track != 0) result.AddTag("ID3v1:TRACK", legacy.Track.ToString());
            }

            if (types.HasFlag(TagTypes.Xiph) && file.GetTag(TagTypes.Xiph) is TagLib.Ogg.XiphComment xiph)
            {
                foreach (var key in xiph) result.AddTags($"XIPH:{key}", xiph.GetField(key));
            }

            if (types.HasFlag(TagTypes.Ape) && file.GetTag(TagTypes.Ape) is TagLib.Ape.Tag ape)
            {
                foreach (var key in ape)
                {
                    var item = ape.GetItem(key);
                    if (item?.Type == TagLib.Ape.ItemType.Text) result.AddTags($"APE:{key}", item.ToStringArray());
                }
            }

            if (types.HasFlag(TagTypes.Asf) && file.GetTag(TagTypes.Asf) is TagLib.Asf.Tag asf)
            {
                var header = asf.ContentDescriptionObject;
                result.AddTag("ASF:Title", header.Title);
                result.AddTag("ASF:Author", header.Author);
                result.AddTag("ASF:Copyright", header.Copyright);
                result.AddTag("ASF:Description", header.Description);
                result.AddTag("ASF:Rating", header.Rating);
                foreach (var field in asf)
                {
                    if (field.Type is TagLib.Asf.DataType.Unicode or TagLib.Asf.DataType.Word or TagLib.Asf.DataType.DWord)
                        result.AddTag($"ASF:{field.Name}", field.ToString());
                }

                foreach (var record in asf.MetadataLibraryObject)
                {
                    if (record.Type == TagLib.Asf.DataType.Unicode)
                        result.AddTag($"ASF:{record.Name}", record.ToString());
                }
            }

            foreach (var type in RiffTypes)
            {
                if (!types.HasFlag(type) || file.GetTag(type) is not TagLib.Riff.ListTag riff) continue;
                var fields = new TagLib.Riff.List(riff.Render());
                foreach (var key in fields.Keys)
                    result.AddTags($"{type}:{key}", fields.GetValuesAsStrings(key));
            }

            if (types.HasFlag(TagTypes.Apple) && file.GetTag(TagTypes.Apple) is AppleTag apple)
            {
                foreach (var box in apple)
                {
                    var name = box.BoxType.ToString(StringType.Latin1);
                    if (name == "----")
                    {
                        var (mean, field) = AppleTagFields.Identity(box);
                        name = $"----:{mean}:{field}";
                    }

                    foreach (var data in box.Children.OfType<AppleDataBox>())
                    {
                        // Text on a JPEG or arbitrary binary atom also tries to decode its bytes.
                        if (data.Flags == (uint)AppleDataBox.FlagType.ContainsText)
                            result.AddTag($"MP4:{name}", data.Text);
                        else if (data.Flags == 2) // UTF-16BE text
                            result.AddTag($"MP4:{name}", data.Data.ToString(StringType.UTF16BE));
                    }
                }
            }

            return result;
        }

        public (Dictionary<string, List<string>> Tags, int? DurationSeconds) ExtractTagsAndDuration(string path)
        {
            var isMp3 = Mp3DurationReader.IsMp3Path(path);
            // MP3 duration comes from AudioDurationResolver, not TagLib's first-frame estimate.
            using var file = Open(path, isMp3 ? ReadStyle.None : ReadStyle.Average);
            var duration = isMp3 ? TimeSpan.Zero : file.Properties?.Duration ?? TimeSpan.Zero;
            var result = ExtractTags(file);

            // AudioDurationResolver owns MP3 duration. Returning no MP3 duration here
            // prevents both duplicate frame scans and first-frame estimates.
            var durationSeconds = isMp3 ? null : MediaDuration.FromTimeSpan(duration);
            return (result, durationSeconds);
        }

        internal static string ReadAppleText(TagLib.Mpeg4.AppleTag tag, string id)
        {
            return tag.DataBoxes(FixAppleId(id)).FirstOrDefault()?.Text;
        }

        private static ReadOnlyByteVector FixAppleId(string id)
        {
            // Apple box IDs are 4 bytes. Tags commonly use "©" which is 0xA9 as a single byte (Latin-1),
            // not the 2-byte UTF-8 sequence (0xC2 0xA9). Using UTF-8 here breaks lookups for all "©" boxes
            // (©nam/©alb/©ART/©cmt/etc) and results in missing tags for many M4B files.
            try
            {
                var bytes = System.Text.Encoding.Latin1.GetBytes(id);
                if (bytes.Length == 4) return new ReadOnlyByteVector(bytes);
                if (bytes.Length == 3) return new ReadOnlyByteVector(0xa9, bytes[0], bytes[1], bytes[2]);
            }
            catch
            {
                // best-effort; fall through to empty
            }

            return new ReadOnlyByteVector();
        }
    }
}
