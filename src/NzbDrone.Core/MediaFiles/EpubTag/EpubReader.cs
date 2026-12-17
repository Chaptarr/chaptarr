using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using NzbDrone.Core.MediaFiles.TagExtraction;
using VersOne.Epub.Internal;

namespace VersOne.Epub
{
    internal static class EpubReader
    {
        internal static void ReadTags(string path, Dictionary<string, List<string>> tags)
        {
            using var archive = ZipFile.OpenRead(path);
            var package = RootFilePathReader.GetRootFilePathAsync(archive).GetAwaiter().GetResult();
            using var stream = archive.GetEntry(package)?.Open() ?? throw new InvalidDataException("EPUB package not found");
            var document = XmlUtils.LoadDocumentAsync(stream).GetAwaiter().GetResult();
            XNamespace opf = "http://www.idpf.org/2007/opf";
            var metadata = document.Element(opf + "package")?.Element(opf + "metadata")
                ?? throw new InvalidDataException("EPUB metadata not found");

            foreach (var node in metadata.Elements())
            {
                // EPUB 2 uses name/content. EPUB 3 uses property/element text, including refinements.
                var key = node.Name.LocalName;
                var value = node.Value;
                string Attribute(string name) => node.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;
                tags.AddTag("file-as", Attribute("file-as"));
                switch (key)
                {
                    case "meta":
                        key = Attribute("property") ?? Attribute("name");
                        value = Attribute("content") ?? value;
                        if (key == "calibre:series") tags.AddTag("series", value);
                        if (key == "calibre:series_index") tags.AddTag("series-part", value);
                        break;
                    case "identifier":
                        var scheme = Attribute("scheme") ?? "unknown";
                        key = $"identifier_{scheme}";
                        if (scheme.Equals("isbn", StringComparison.OrdinalIgnoreCase) ||
                            scheme.Equals("asin", StringComparison.OrdinalIgnoreCase)) tags.AddTag(scheme, value);
                        break;
                    case "creator":
                        key = "creator_" + (Attribute("role") ?? "creator");
                        tags.AddTag("author", value);
                        tags.AddTag("authors", value);
                        break;
                    case "contributor":
                        key = "contributor_" + (Attribute("role") ?? "contributor");
                        break;
                    case "date" when Attribute("event") is string kind:
                        key = "date_" + kind;
                        break;
                    case "subject":
                        key = "EPUB:subject";
                        break;
                }

                tags.AddTag(key, value);
            }
        }
    }
}
