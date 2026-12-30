using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Download;
using NzbDrone.Core.Extras;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;

namespace Chaptarr.Core.Test.MediaFiles
{
    public partial class ImportApprovedBooksAdditionalCopyFixture
    {
        [Test]
        public void path_builder_reports_missing_media_type_root_folder()
        {
            var author = new Author { Name = "David Archer", AudiobookRootFolderPath = "/audiobooks" };
            var builder = new AuthorPathBuilder(null, null);

            var ex = Assert.Throws<MissingRootFolderException>(() => builder.BuildPathForQuality(author, Quality.EPUB, useExistingRelativeFolder: false));

            Assert.That(ex, Is.InstanceOf<ArgumentException>());
            Assert.That(ex.MediaType, Is.EqualTo(BookMediaType.Ebook));
            Assert.That(ex.Reason, Is.EqualTo("Author 'David Archer' has no ebook root folder. Edit the author, set its ebook root folder, and import again."));
        }

        [Test]
        public void import_without_root_folder_for_media_type_is_rejected_with_actionable_reason()
        {
            var scratch = Path.Combine(Path.GetTempPath(), "issue-233-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            try
            {
                var (profile, author, book, edition) = CreateAudiobookConversionGraph(233);
                profile.ConvertToQualityId = null;
                var source = Path.Combine(scratch, "incoming.m4b");
                File.WriteAllText(source, "new recording");
                var media = new StubMediaFileService();
                var mover = new StubMoveBookFiles
                {
                    // What the real path builder throws when the author has no root for the file's media type.
                    DestinationForFile = local => throw new MissingRootFolderException(local.Author, BookMediaType.Audiobook)
                };
                var service = new ImportApprovedBooks(media, new StubMetadataTagService(), new StubMediaInfoExtractor(),
                    Proxy<IAuthorService>(), CreateBookService(new List<Book> { book }).Service, CreateEditionService(new List<Edition> { edition }),
                    new StubRecycleBinProvider(), Proxy<IExtraService>(), mover, Proxy<IHistoryService>(),
                    Proxy<NzbDrone.Core.Download.History.IDownloadHistoryService>(), new NoOpEventAggregator(), new NzbDrone.Core.MediaCover.DeferredCoverService(NLog.LogManager.GetCurrentClassLogger(), null),
                    Proxy<IManageCommandQueue>(), Proxy<ISeriesBookLinkService>(), Proxy<ISeriesService>(),
                    Proxy<IQualityProfileService>(), Proxy<IM4bConversionService>(), LogManager.GetCurrentClassLogger());
                var local = new LocalBook { Path = source, Author = author, Book = book, Edition = edition,
                    Quality = new QualityModel(Quality.M4B),
                    Size = new FileInfo(source).Length, Modified = File.GetLastWriteTimeUtc(source) };

                var result = service.Import(new List<ImportDecision<LocalBook>> { new(local) }, true,
                    new DownloadClientItem { DownloadId = "issue-233" }, ImportMode.Copy).Single();

                Assert.That(result.Result, Is.Not.EqualTo(ImportResultType.Imported));
                Assert.That(result.Errors.Single(), Does.Contain("has no audiobook root folder"));
                Assert.That(result.Errors.Single(), Does.Not.StartWith("Import failed:"));
                Assert.That(File.ReadAllText(source), Is.EqualTo("new recording"));
                Assert.That(mover.CopyCalls + mover.MoveCalls, Is.Zero);
            }
            finally
            {
                Directory.Delete(scratch, true);
            }
        }
    }
}
