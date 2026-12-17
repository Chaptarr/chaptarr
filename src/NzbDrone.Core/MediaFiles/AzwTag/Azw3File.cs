using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NzbDrone.Core.MediaFiles.TagExtraction;

namespace NzbDrone.Core.MediaFiles.Azw
{
    internal static class Azw3File
    {
        // EXTH records have numeric IDs, not a text/binary flag. Decode only defined text
        // types. Offsets, DRM credentials, watermarks and opaque records are not tags.
        private static readonly Dictionary<int, string> TextFields = new()
        {
            [100] = "author", [101] = "publisher", [102] = "imprint", [103] = "description",
            [104] = "isbn", [105] = "EXTH:subject", [106] = "publish_date", [107] = "EXTH:review",
            [108] = "contributor", [109] = "rights", [110] = "subject_code", [111] = "type",
            [112] = "source", [113] = "asin", [114] = "version", [117] = "adult",
            [118] = "price", [119] = "currency", [122] = "fixed-layout", [123] = "book-type",
            [124] = "orientation-lock", [126] = "original-resolution", [127] = "zero-gutter",
            [128] = "zero-margin", [129] = "cover", [132] = "region-magnification",
            [200] = "dictionary-short-name", [501] = "cdeType", [502] = "last_update_time",
            [503] = "EXTH:updated_title", [504] = "EXTH:504:asin", [508] = "title_katakana",
            [517] = "creator_katakana", [522] = "publisher_katakana", [524] = "language",
            [525] = "primary-writing-mode", [527] = "page-progression-direction",
            [528] = "override-kindle-fonts", [534] = "input-source-type",
            [535] = "kindlegen-build", [536] = "container-info", [538] = "container-resolution",
            [539] = "container-mimetype", [543] = "container-id"
        };

        internal static void ReadTags(string path, Dictionary<string, List<string>> tags)
        {
            // Only PalmDB record zero contains the MOBI header and its metadata.
            using var file = File.OpenRead(path);
            Span<byte> directory = stackalloc byte[90];
            file.ReadExactly(directory);
            var records = BinaryPrimitives.ReadUInt16BigEndian(directory[76..]);
            if (!directory.Slice(60, 8).SequenceEqual("BOOKMOBI"u8) || records == 0)
                throw new InvalidDataException("Invalid MOBI directory");

            var start = BinaryPrimitives.ReadUInt32BigEndian(directory[78..]);
            var end = records == 1 ? file.Length : BinaryPrimitives.ReadUInt32BigEndian(directory[86..]);
            if (start >= end || end > file.Length || end - start > 16 * 1024 * 1024)
                throw new InvalidDataException("Invalid MOBI metadata record size");

            file.Position = start;
            var header = new byte[end - start];
            file.ReadExactly(header);
            int Number(int offset) => BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(offset));
            if (!header.AsSpan(16, 4).SequenceEqual("MOBI"u8)) throw new InvalidDataException("Missing MOBI header");
            var codepage = Number(28);
            var encoding = codepage == 65001 ? Encoding.UTF8 : CodePagesEncodingProvider.Instance.GetEncoding(codepage)
                ?? throw new InvalidDataException($"Unknown MOBI codepage {codepage}");
            tags.AddTag("title", encoding.GetString(header, Number(84), Number(88)));

            if (Number(20) < 116 || (Number(128) & 0x40) == 0) return;
            var offset = checked(16 + Number(20));
            if (!header.AsSpan(offset, 4).SequenceEqual("EXTH"u8)) throw new InvalidDataException("Missing EXTH header");
            var limit = checked(offset + Number(offset + 4));
            var count = Number(offset + 8);
            offset += 12;
            if (limit > header.Length || count < 0 || count > (limit - offset) / 8)
                throw new InvalidDataException("Invalid EXTH header");

            for (var i = 0; i < count; i++)
            {
                var id = Number(offset);
                var length = Number(offset + 4);
                if (length < 8 || length > limit - offset) throw new InvalidDataException("Invalid EXTH record");
                if (TextFields.TryGetValue(id, out var key))
                {
                    var value = encoding.GetString(header, offset + 8, length - 8).TrimEnd('\0');
                    tags.AddTag(key, value);
                    if (id == 100) tags.AddTag("authors", value);
                }

                offset += length;
            }
        }
    }
}
