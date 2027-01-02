using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Chaptarr.Core.Test.Common;
using NzbDrone.Common.Disk;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using System.IO.Abstractions;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Configuration;
using static Chaptarr.Core.Test.Common.InterfaceProxy;
using PdfSharpCore.Pdf;

namespace Chaptarr.Core.Test.MediaFiles
{
    [TestFixture]
    public class EBookTagServiceFixture
    {
        private static readonly NLog.Logger Logger = LogManager.GetLogger("ebook-read");

        [TestCase(typeof(OperationCanceledException))]
        [TestCase(typeof(TaskCanceledException))]
        [TestCase(typeof(OutOfMemoryException))]
        public void interrupted_reads_must_not_become_per_file_rejections(Type failure)
        {
            var error = (Exception)Activator.CreateInstance(failure);
            var file = Proxy<IFileInfo>((method, _) => method.Name == "get_Extension" ? throw error : "Book.epub");
            var reader = new EBookTagService(null, null, null, null, null, Logger);
            Assert.That(Assert.Catch(() => reader.ReadAllTags(file)), Is.SameAs(error));
        }

        [TestCase(".epub")]
        [TestCase(".kepub")]
        public void repeated_identifiers_credits_and_package_fields_survive(string extension)
        {
            var tags = Read(extension, path =>
            {
                using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
                void Add(string name, string xml)
                {
                    using var output = new StreamWriter(archive.CreateEntry(name).Open());
                    output.Write(xml);
                }

                Add("META-INF/container.xml", """
                    <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                      <rootfiles><rootfile full-path="book.opf"/></rootfiles>
                    </container>
                    """);
                Add("book.opf", """
                    <package xmlns="http://www.idpf.org/2007/opf" xmlns:opf="http://www.idpf.org/2007/opf"
                             xmlns:dc="http://purl.org/dc/elements/1.1/" version="3.0">
                      <metadata>
                        <dc:title>First title</dc:title><dc:title>Second title</dc:title>
                        <dc:identifier opf:scheme="ISBN">9781234</dc:identifier>
                        <dc:identifier opf:scheme="ISBN">9785678</dc:identifier>
                        <dc:creator opf:role="aut" opf:file-as="Sort, One">One</dc:creator><dc:creator opf:role="aut">Two</dc:creator>
                        <meta name="title" content="Another title"/>
                        <meta name="credit" content="A"/><meta property="credit">B</meta>
                        <meta property="vendor:credit" refines="#main">C</meta>
                        <meta property="vendor:description">Plot</meta>
                        <meta name="calibre:timestamp" content="2020-01-01T10:30:00Z"/>
                        <meta property="dcterms:modified">2021-02-03T00:00:00Z</meta>
                        <dc:date opf:event="modification">2019-04-05</dc:date>
                        <meta name="calibre:user_metadata:#read" content="Private reading notes"/>
                        <meta property="vendor:empty"> </meta>
                      </metadata>
                    </package>
                    """);
            });

            Assert.That(tags["title"], Is.EqualTo(new[] { "First title", "Second title", "Another title" }));
            Assert.That(tags["identifier_isbn"], Is.EqualTo(new[] { "9781234", "9785678" }));
            Assert.That(tags["file-as"], Is.EqualTo(new[] { "Sort, One" }));
            Assert.That(tags["calibre:user_metadata:#read"], Is.EqualTo(new[] { "Private reading notes" }));
            Assert.That(TagExclusionPolicy.IsExcludedFromMatching("calibre:user_metadata:#read"), Is.True);
            Assert.That(tags["creator_aut"], Is.EqualTo(new[] { "One", "Two" }));
            Assert.That(tags["credit"], Is.EqualTo(new[] { "A", "B" }));
            Assert.That(tags["vendor:credit"], Is.EqualTo(new[] { "C" }));
            Assert.That(tags["vendor:description"], Is.EqualTo(new[] { "Plot" }));
            Assert.That(tags["calibre:timestamp"].Single(), Is.EqualTo("2020-01-01T10:30:00Z"));
            Assert.That(tags["dcterms:modified"].Single(), Is.EqualTo("2021-02-03T00:00:00Z"));
            Assert.That(tags["date_modification"].Single(), Is.EqualTo("2019-04-05"));
            Assert.That(tags.ContainsKey("vendor:empty"), Is.False);
        }

        [TestCase(".mobi", true)]
        [TestCase(".azw", true)]
        [TestCase(".azw3", true)]
        [TestCase(".mobi", false)]
        public void kindle_header_with_and_without_extended_records(string extension, bool extended)
        {
            var tags = Read(extension, path =>
            {
                var data = new byte[720];
                void Write(int offset, int number) => BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(offset), number);
                "BOOKMOBI"u8.CopyTo(data.AsSpan(60));
                data[77] = 2;
                Write(78, 100);
                Write(86, data.Length - 1);
                "MOBI"u8.CopyTo(data.AsSpan(116));
                Write(120, 232);
                Write(128, 65001);
                Write(184, 600);
                Write(188, 5);
                "Title"u8.CopyTo(data.AsSpan(700));
                if (extended)
                {
                    Write(228, 0x40);
                    "EXTH"u8.CopyTo(data.AsSpan(348));
                    var offset = 360;
                    var records = new[] { (100, "A"), (100, "B"), (108, "C"), (503, "Full title"),
                        (104, "ISBN: unknown"), (208, "watermark"), (1, "DRM"), (999, "unknown") };
                    Write(356, records.Length);
                    foreach (var (id, text) in records)
                    {
                        var size = 8 + Encoding.UTF8.GetBytes(text, data.AsSpan(offset + 8));
                        Write(offset, id);
                        Write(offset + 4, size);
                        offset += size;
                    }

                    Write(352, offset - 348);
                }

                File.WriteAllBytes(path, data);
            });
            Assert.That(tags["title"], Is.EqualTo(new[] { "Title" }));
            if (!extended) return;
            Assert.That(tags["EXTH:updated_title"], Is.EqualTo(new[] { "Full title" }));
            Assert.That(tags["author"], Is.EqualTo(new[] { "A", "B" }));
            Assert.That(tags["contributor"], Is.EqualTo(new[] { "C" }));
            Assert.That(tags["isbn"], Is.EqualTo(new[] { "ISBN: unknown" }));
            Assert.That(tags.Values.SelectMany(list => list), Has.None.EqualTo("watermark").And.None.EqualTo("DRM").And.None.EqualTo("unknown"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void pdf_info_survives_even_when_xmp_is_unreadable(bool valid)
        {
            var tags = Read(".pdf", path =>
            {
                using var document = new PdfDocument();
                document.AddPage();
                document.Info.Elements.SetString("/Unlisted", "Credit");
                var metadata = new PdfDictionary(document);
                metadata.Elements.SetName("/Type", "/Metadata");
                metadata.Elements.SetName("/Subtype", "/XML");
                var xmp = """
                    <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:d="http://purl.org/dc/elements/1.1/">
                       <rdf:Description d:description="Plot" xmlns:calibre="http://calibre-ebook.com/xmp-namespace">
                         <calibre:timestamp>2020-01-01T10:30:00Z</calibre:timestamp>
                         <d:subject>Fantasy</d:subject>
                         <d:creator><rdf:Seq><rdf:li>First</rdf:li><rdf:li>Second</rdf:li></rdf:Seq></d:creator>
                       </rdf:Description>
                    </rdf:RDF>
                    """;
                metadata.CreateStream(Encoding.UTF8.GetBytes(valid ? xmp : "<broken"));
                document.Internals.AddObject(metadata);
                document.Internals.Catalog.Elements["/Metadata"] = metadata.Reference;
                document.Save(path);
            });

            Assert.That(tags["Unlisted"], Is.EqualTo(new[] { "Credit" }));
            if (valid)
            {
                Assert.That(tags["XMP:dc:creator"], Is.EqualTo(new[] { "First", "Second" }));
                Assert.That(tags["XMP:dc:subject"], Is.EqualTo(new[] { "Fantasy" }));
                Assert.That(TagExclusionPolicy.IsExcludedFromMatching("XMP:dc:subject"), Is.True);
                Assert.That(tags["XMP:dc:description"], Is.EqualTo(new[] { "Plot" }));
                Assert.That(tags["XMP:calibre:timestamp"].Single(), Is.EqualTo("2020-01-01T10:30:00Z"));
            }
        }

        private static Dictionary<string, List<string>> Read(string extension, Action<string> write)
        {
            var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}{extension}");
            try
            {
                write(path);
                return new EBookTagService(null, null, null, null, null, Logger)
                    .ReadAllTags(new FileSystem().FileInfo.FromFileName(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void unmapped_refresh_round_trips_fields_without_duplicate_writes(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var repository = new MediaFileRepository(database, Proxy<IEventAggregator>((_, _) => null));
                var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.pdf");
                try
                {
                    using (var pdf = new PdfDocument())
                    {
                        pdf.AddPage();
                        pdf.Info.Title = "Title";
                        pdf.Info.Elements.SetString("/CUSTOM:Credit", "Real credit");
                        pdf.Info.Elements.SetString("/CUSTOM:Description", "Other title");
                        pdf.Save(path);
                    }

                    var info = new FileSystem().FileInfo.FromFileName(path);
                    var file = repository.Insert(new BookFile
                    {
                        Path = path, MediaType = "ebook", EditionId = 0, Size = info.Length,
                        Modified = info.LastWriteTimeUtc, DateAdded = DateTime.UtcNow,
                        Quality = new QualityModel(Quality.EPUB), MediaInfo = new MediaInfoModel(),
                        AllTags = new() { ["title"] = new() { "Title" } }
                    });
                    var reader = new EBookTagService(null, null, null, null, null, Logger);
                    var service = TagServiceTestFactory.Metadata(null, reader, Logger, null);
                    var media = new MediaFileService(repository, null, null, null, Logger);
                    var disk = Proxy<IDiskProvider>((_, _) => info);
                    var reads = new UnmappedFileStoredEvidence(disk, service, Logger, "Test");
                    Assert.That(reads.TryRefresh(file, out _), Is.True);
                    Assert.That(reads.Updated, Is.EqualTo(1));
                    reads.Save(media);
                    var saved = repository.Get(file.Id);
                    var visible = new Dictionary<string, List<string>>(saved.AllTags, StringComparer.OrdinalIgnoreCase);
                    Assert.That(visible["CUSTOM:Description"], Is.EqualTo(new[] { "Other title" }));
                    var evidence = saved.AllTags.Where(p => !TagExclusionPolicy.IsExcludedFromMatching(p.Key)).SelectMany(p => p.Value);
                    Assert.That(evidence, Does.Contain("Real credit").And.Not.Contain("Other title"));
                    var second = new UnmappedFileStoredEvidence(disk, service, Logger, "Test");
                    Assert.That(second.TryRefresh(saved, out _), Is.True);
                    Assert.That(second.Reused, Is.EqualTo(1));
                    Assert.That(second.Reread, Is.Zero);
                }
                finally
                {
                    File.Delete(path);
                }
            });
        }

        [Test]
        public void file_without_calibre_id_should_return_before_root_lookup()
        {
            var config = Proxy<IConfigService>((_, _) => false);
            var service = new EBookTagService(null, null, config, null, null, LogManager.GetLogger("test"));
            Assert.DoesNotThrow(() => service.WriteTags(new BookFile { Path = Path.Combine(Path.GetTempPath(), "untracked.epub") }, false, true));
        }

        [Test]
        public void pdf_metadata_should_be_read_with_the_current_image_dependency()
        {
            var path = Path.Combine(Path.GetTempPath(), "chaptarr-pdf-metadata-" + Guid.NewGuid().ToString("N") + ".pdf");
            try
            {
                using (var document = new PdfDocument())
                {
                    document.AddPage();
                    document.Info.Title = "Metadata Compatibility";
                    document.Info.Author = "Test Author";
                    document.Save(path);
                }

                var service = new EBookTagService(null, null, null, null, null, LogManager.GetLogger("test"));
                var tags = service.ReadAllTags(new FileInfoWrapper(new FileSystem(), new FileInfo(path)));

                Assert.That(tags["title"], Is.EqualTo(new[] { "Metadata Compatibility" }));
                Assert.That(tags["authors"], Is.EqualTo(new[] { "Test Author" }));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void epub_open_failures_should_surface_unwrapped()
        {
            // A zip with no META-INF/container.xml fails inside the async schema reader. Callers
            // classify the exception type, so it must not arrive wrapped in an AggregateException.
            var path = Path.Combine(Path.GetTempPath(), "chaptarr-epub-no-container-" + Guid.NewGuid().ToString("N") + ".epub");
            try
            {
                using (var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
                {
                    archive.CreateEntry("mimetype");
                }

                var ex = Assert.Catch(() => VersOne.Epub.EpubReader.ReadTags(path, new Dictionary<string, List<string>>()));

                Assert.That(ex, Is.Not.InstanceOf<AggregateException>());
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void cancellation_and_out_of_memory_should_not_be_reported_as_unreadable_files()
        {
            Assert.Multiple(() =>
            {
                Assert.That(EBookTagService.IsTagReadFailure(new OperationCanceledException()), Is.False);
                Assert.That(EBookTagService.IsTagReadFailure(new System.Threading.Tasks.TaskCanceledException()), Is.False);
                Assert.That(EBookTagService.IsTagReadFailure(new OutOfMemoryException()), Is.False);
                Assert.That(EBookTagService.IsTagReadFailure(new InsufficientMemoryException()), Is.False);
                Assert.That(EBookTagService.IsTagReadFailure(new IOException()), Is.True);
                Assert.That(EBookTagService.IsTagReadFailure(new InvalidDataException()), Is.True);
            });
        }

        [TestCase(".epub")]
        [TestCase(".azw3")]
        [TestCase(".pdf")]
        public void unreadable_file_should_still_throw_tag_extraction_exception(string extension)
        {
            var path = Path.Combine(Path.GetTempPath(), "chaptarr-corrupt-ebook-" + Guid.NewGuid().ToString("N") + extension);
            try
            {
                File.WriteAllText(path, "this is not a valid ebook file");

                var service = new EBookTagService(null, null, null, null, null, LogManager.GetLogger("test"));

                Assert.Throws<NzbDrone.Core.MediaFiles.TagExtraction.TagExtractionException>(
                    () => service.ReadAllTags(new FileInfoWrapper(new FileSystem(), new FileInfo(path))));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
