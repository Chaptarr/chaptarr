using System;
using System.IO;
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

                var ex = Assert.Catch(() => VersOne.Epub.EpubReader.OpenBook(path));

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
