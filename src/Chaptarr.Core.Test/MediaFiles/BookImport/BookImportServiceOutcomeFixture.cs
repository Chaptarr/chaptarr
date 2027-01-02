using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Messaging;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.MediaFiles.BookImport.Services;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace Chaptarr.Core.Test.MediaFiles.BookImport
{
    [TestFixture]
    public class BookImportServiceOutcomeFixture
    {
        private sealed class StubMediaFileService : IMediaFileService
        {
            public System.Collections.Generic.List<NzbDrone.Core.MediaFiles.BookFile> GetExisting(System.Collections.Generic.IEnumerable<int> ids) => throw new System.NotImplementedException();

            public void ValidateReplacementFiles(System.Collections.Generic.List<BookFile> replacedFiles,
                System.Collections.Generic.IReadOnlyCollection<NzbDrone.Core.MediaFiles.BookImport.Manual.ManualImportReplacementFile> confirmedFiles)
                => throw new System.NotSupportedException("This test adapter does not support replacement validation.");

            public void ReplaceMany(System.Collections.Generic.List<BookFile> bookFiles, System.Collections.Generic.List<BookFile> replacedFiles,
                DeleteMediaFileReason reason, System.Collections.Generic.IReadOnlyCollection<NzbDrone.Core.MediaFiles.BookImport.Manual.ManualImportReplacementFile> confirmedFiles,
                System.Action<System.Action<System.Data.IDbConnection, System.Data.IDbTransaction>> persist)
                => throw new System.NotSupportedException("This test adapter does not support transactional replacement.");

            private int _nextId = 1000;
            private readonly Dictionary<string, BookFile> _stored = new(StringComparer.OrdinalIgnoreCase);

            public int AddManyCalls { get; private set; }
            public int UpdateCalls { get; private set; }
            public int BulkPathCalls { get; private set; }
            public int SinglePathCalls { get; private set; }
            public bool IgnoreUpdates { get; set; }

            public void Seed(BookFile file)
            {
                _stored[file.Path] = Clone(file);
                _nextId = Math.Max(_nextId, file.Id);
            }

            public BookFile Stored(string path)
            {
                return _stored.TryGetValue(path, out var file) ? Clone(file) : null;
            }

            public BookFile Add(BookFile bookFile)
            {
                bookFile.Id = ++_nextId;
                _stored[bookFile.Path] = Clone(bookFile);
                return bookFile;
            }

            public void AddMany(List<BookFile> bookFiles)
            {
                AddManyCalls++;
                foreach (var file in bookFiles)
                {
                    file.Id = ++_nextId;
                    _stored[file.Path] = Clone(file);
                }
            }

            public void Update(BookFile bookFile)
            {
                UpdateCalls++;
                if (!IgnoreUpdates)
                {
                    _stored[bookFile.Path] = Clone(bookFile);
                }
            }
            public (int Relinked, int Reclassified) RelinkAndClassifyFilesByBook(int bookId, int? editionId, NzbDrone.Core.Books.BookMediaType mediaType, NzbDrone.Core.MediaFiles.AudioProductionCorrection correction, System.Data.IDbConnection connection, System.Data.IDbTransaction transaction) => throw new System.NotSupportedException();

            public void Update(List<BookFile> bookFiles)
            {
                foreach (var file in bookFiles ?? new List<BookFile>())
                {
                    Update(file);
                }
            }

            public void Delete(BookFile bookFile, DeleteMediaFileReason reason) => throw new NotImplementedException();
            public void DeleteMany(List<BookFile> bookFiles, DeleteMediaFileReason reason) => throw new NotImplementedException();
            public List<System.IO.Abstractions.IFileInfo> FilterUnchangedFiles(List<System.IO.Abstractions.IFileInfo> files, FilterFilesType filter) => throw new NotImplementedException();
            public List<BookFile> GetFilesByAuthor(int authorId) => new();
            public List<BookFile> GetFilesByBook(int bookId) => new();
            public List<BookFile> GetFilesByBooks(List<int> bookIds) => new();
            public List<BookFile> GetFilesByEdition(int editionId) => new();
            public List<BookFile> GetUnmappedFiles() => new();
            public BookFile Get(int id) => _stored.Values.Where(file => file.Id == id).Select(Clone).FirstOrDefault();
            public List<BookFile> Get(IEnumerable<int> ids) => new();
            public List<BookFile> GetFilesWithBasePath(string path) => new();
            public List<BookFile> GetFilesWithBasePath(string path, string mediaType) => new();
            public List<BookFile> GetFileWithPath(List<string> paths)
            {
                BulkPathCalls++;
                return paths?.Select(Stored).Where(file => file != null).ToList() ?? new List<BookFile>();
            }
            public BookFile GetFileWithPath(string path)
            {
                SinglePathCalls++;
                return Stored(path);
            }
            public void UpdateMediaInfo(List<BookFile> bookFiles) { }
            public List<BookFile> GetFilesByAuthorAndMediaType(int authorId, string mediaType) => new();

            private static BookFile Clone(BookFile file)
            {
                if (file == null)
                {
                    return null;
                }

                return new BookFile
                {
                    Id = file.Id,
                    Path = file.Path,
                    EditionId = file.EditionId,
                    Edition = file.Edition,
                    Part = file.Part,
                    PartCount = file.PartCount,
                    Size = file.Size,
                    Modified = file.Modified,
                    DateAdded = file.DateAdded,
                    Quality = file.Quality,
                    MediaInfo = file.MediaInfo,
                    MediaType = file.MediaType,
                    AllTags = file.AllTags,
                    DurationSeconds = file.DurationSeconds,
                    CalibreId = file.CalibreId,
                    Author = file.Author,
                    LastMatchAttempt = file.LastMatchAttempt,
                    MatchDetails = file.MatchDetails,
                    MatchProvenance = file.MatchProvenance
                };
            }
        }

        private sealed class StubMediaInfoExtractor : IMediaInfoExtractor
        {
            public int ExtractMediaInfoCalls { get; private set; }
            public int GetDurationCalls { get; private set; }

            public MediaInfoModel ExtractMediaInfo(string filePath)
            {
                ExtractMediaInfoCalls++;
                return new MediaInfoModel();
            }

            public TimeSpan GetDuration(string filePath)
            {
                GetDurationCalls++;
                return TimeSpan.Zero;
            }

            public bool IsAudiobookFile(string filePath, MediaInfoModel mediaInfo = null) => false;
        }

        private sealed class CapturingEventAggregator : IEventAggregator
        {
            public List<IEvent> Events { get; } = new();
            public void PublishEvent<TEvent>(TEvent @event) where TEvent : class, IEvent => Events.Add(@event);
        }

        private class ThrowingProxy<T> : DispatchProxy where T : class
        {
            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                throw new NotImplementedException($"Unexpected call to {typeof(T).Name}.{targetMethod?.Name}");
            }
        }

        private class BookServiceProxy : DispatchProxy
        {
            public Book Book { get; set; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod?.Name == nameof(IBookService.GetBook))
                {
                    return Book?.Id == (int)args[0] ? Book : null;
                }

                throw new NotImplementedException($"Unexpected call to IBookService.{targetMethod?.Name}");
            }
        }

        private class EditionServiceProxy : DispatchProxy
        {
            public List<Edition> Editions { get; set; } = new();
            public List<Edition> MonitoredSelections { get; } = new();

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod?.Name == nameof(IEditionService.GetEdition))
                {
                    return Editions.FirstOrDefault(edition => edition.Id == (int)args[0]);
                }

                if (targetMethod?.Name == nameof(IEditionService.GetEditionsByBook))
                {
                    return Editions.Where(edition => edition.BookId == (int)args[0]).ToList();
                }

                if (targetMethod?.Name == nameof(IEditionService.SetMonitored))
                {
                    var selected = (Edition)args[0];
                    MonitoredSelections.Add(selected);
                    foreach (var edition in Editions.Where(edition => edition.BookId == selected.BookId))
                    {
                        edition.Monitored = edition.Id == selected.Id;
                        if (edition.Id != selected.Id)
                        {
                            edition.ManualAdd = false;
                        }
                    }

                    return Editions.Where(edition => edition.BookId == selected.BookId).ToList();
                }

                throw new NotImplementedException($"Unexpected call to IEditionService.{targetMethod?.Name}");
            }
        }

        private class DiskProviderProxy : DispatchProxy
        {
            public Dictionary<string, (long Size, DateTime Modified)> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
            public int GetFileSizeCalls { get; private set; }
            public int FileGetLastWriteCalls { get; private set; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                var path = args?.Length > 0 ? args[0] as string : null;
                if (targetMethod?.Name == nameof(IDiskProvider.FileExists))
                {
                    return path != null && Files.ContainsKey(path);
                }

                if (targetMethod?.Name == nameof(IDiskProvider.GetFileSize))
                {
                    GetFileSizeCalls++;
                    return Files[path].Size;
                }

                if (targetMethod?.Name == nameof(IDiskProvider.FileGetLastWrite))
                {
                    FileGetLastWriteCalls++;
                    return Files[path].Modified;
                }

                throw new NotImplementedException($"Unexpected call to IDiskProvider.{targetMethod?.Name}");
            }
        }

        private sealed class Context
        {
            public BookImportService Sut { get; init; }
            public List<NzbDrone.Core.MediaCover.Commands.DownloadBookMediaCommand> CoverCommands { get; init; }
            public StubMediaFileService MediaFiles { get; init; }
            public DiskProviderProxy Disk { get; init; }
            public EditionServiceProxy Editions { get; init; }
            public Book Book { get; init; }
            public Edition TargetEdition { get; init; }
            public CapturingEventAggregator Events { get; init; }
            public StubMediaInfoExtractor MediaInfo { get; init; }
            public CacheManager CacheManager { get; init; }
        }

        private static T Proxy<T>() where T : class => DispatchProxy.Create<T, ThrowingProxy<T>>();

        private static Context CreateContext(IMainDatabase database = null, BookMediaType mediaType = BookMediaType.Ebook)
        {
            var author = new Author { Id = 1, Name = "Author", Path = @"C:\books\Author".AsOsAgnostic(), HardcoverAuthorId = "101" };
            var book = new Book
            {
                Id = 10,
                AuthorId = author.Id,
                Author = author,
                Title = "Book",
                CleanTitle = "book",
                MediaType = mediaType,
                HardcoverBookId = "201"
            };
            var edition = new Edition { Id = 20, BookId = book.Id, Book = book, Title = book.Title, Monitored = true, IsEbook = mediaType == BookMediaType.Ebook, HardcoverEditionId = "301" };

            var events = new CapturingEventAggregator();
            if (database != null)
            {
                author.Id = 0;
                author.CleanName = "author";
                author.TitleSlug = "author";
                author.Added = DateTime.UtcNow;
                new AuthorRepository(database, events, LogManager.GetCurrentClassLogger()).Insert(author);
                book.Id = 0;
                book.AuthorId = author.Id;
                book.TitleSlug = "book";
                book.Added = DateTime.UtcNow;
                new BookRepository(database, events).Insert(book);
                edition.Id = 0;
                edition.BookId = book.Id;
                edition.ForeignEditionId = "hc:edition:301";
                new EditionRepository(database, events).Insert(edition);
            }

            var bookService = DispatchProxy.Create<IBookService, BookServiceProxy>();
            ((BookServiceProxy)(object)bookService).Book = book;

            var editionService = DispatchProxy.Create<IEditionService, EditionServiceProxy>();
            var editionProxy = (EditionServiceProxy)(object)editionService;
            editionProxy.Editions.Add(edition);

            var diskProvider = DispatchProxy.Create<IDiskProvider, DiskProviderProxy>();
            var diskProxy = (DiskProviderProxy)(object)diskProvider;
            var mediaFiles = new StubMediaFileService();
            IMediaFileService persistence = database == null ? mediaFiles : new MediaFileService(
                new MediaFileRepository(database, events), events, Proxy<IIngestQueueRepository>(),
                diskProvider, LogManager.GetCurrentClassLogger());
            var mediaInfo = new StubMediaInfoExtractor();
            var cacheManager = new CacheManager();

            var coverCommands = new List<NzbDrone.Core.MediaCover.Commands.DownloadBookMediaCommand>();
            var coverQueue = Chaptarr.Core.Test.Common.InterfaceProxy.Proxy<NzbDrone.Core.Messaging.Commands.IManageCommandQueue>((_, args) =>
            {
                coverCommands.Add((NzbDrone.Core.MediaCover.Commands.DownloadBookMediaCommand)args[0]);
                return new NzbDrone.Core.Messaging.Commands.CommandModel();
            });
            var sut = new BookImportService(
                bookService,
                editionService,
                persistence,
                cacheManager,
                diskProvider,
                mediaInfo,
                events,
                Proxy<IConfigService>(),
                Proxy<IAuthorService>(), new NzbDrone.Core.MediaCover.DeferredCoverService(NLog.LogManager.GetCurrentClassLogger(), null), coverQueue,
                LogManager.GetLogger("BookImportServiceOutcomeFixture"));

            return new Context
            {
                Sut = sut,
                CoverCommands = coverCommands,
                MediaFiles = mediaFiles,
                Disk = diskProxy,
                Editions = editionProxy,
                Book = book,
                TargetEdition = edition,
                Events = events,
                MediaInfo = mediaInfo,
                CacheManager = cacheManager
            };
        }

        [TestCase(false)]
        [TestCase(true)]
        public async System.Threading.Tasks.Task scan_selection_reaches_cover_writer_before_import_finishes(bool batch)
        {
            var context = CreateContext();
            var old = new Edition { Id = 19, BookId = context.Book.Id, Monitored = true, ForeignEditionId = "hc:edition:300",
                Images = new() { new(NzbDrone.Core.MediaCover.MediaCoverTypes.Cover, "https://images.example/old.png") } };
            context.Book.AnyEditionOk = true;
            context.TargetEdition.Monitored = false;
            context.TargetEdition.ForeignEditionId = "hc:edition:301";
            context.TargetEdition.Images = new() { new(NzbDrone.Core.MediaCover.MediaCoverTypes.Cover, "https://images.example/new.png") };
            context.Editions.Editions.Add(old);
            context.Book.Editions = context.Editions.Editions;
            var path = @"C:\library\book\new.epub".AsOsAgnostic();
            context.Disk.Files[path] = (100, DateTime.UtcNow);
            var result = batch
                ? (await context.Sut.ImportFilesAsync(new List<(string, int?, Dictionary<string, List<string>>, int?)> { (path, context.TargetEdition.Id, new(), null) }, context.Book.Id)).Single()
                : await context.Sut.ImportExistingFileAsync(path, context.Book.Id, context.TargetEdition.Id, null, new());
            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Imported), result.ReasonCode);
            Assert.That(context.TargetEdition.Monitored, Is.True);
            Assert.That(context.CoverCommands, Has.Count.EqualTo(1));
            Chaptarr.Core.Test.MediaCover.AudioTagCoverLookupFixture.AssertSelectionCommandReachesDeferredWriter(context.CoverCommands[0], context.Book, old, expectReplaced: true);
        }

        [Test]
        public void calibre_identity_survives_single_and_batch_track_in_place(
            [Values(false, true)] bool postgres,
            [Values(false, true)] bool batch,
            [Values(0, 1, 2)] int existingState,
            [Values(null, 0, 314)] int? cachedId)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var context = CreateContext(database);
                var repository = new MediaFileRepository(database, context.Events);
                var path = @"C:\books\Author\Book\Book.epub".AsOsAgnostic();
                var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var observed = new DiscoveredFileWithMetadata { Path = path, Size = 100, Modified = modified };
                context.Disk.Files[path] = (100, modified);
                if (cachedId.HasValue)
                {
                    context.CacheManager.GetCache<CalibreBook>(typeof(CalibreProxy)).Set(path, new CalibreBook { Id = cachedId.Value });
                }

                var initialId = 0;
                if (existingState > 0)
                {
                    initialId = repository.Insert(new BookFile
                    {
                        Path = path, EditionId = existingState == 2 ? context.TargetEdition.Id : 0,
                        Part = 1, PartCount = 1, Size = observed.Size, Modified = modified,
                        DateAdded = modified, MediaType = "ebook", Quality = new QualityModel(Quality.EPUB),
                        MediaInfo = new MediaInfoModel(), CalibreId = cachedId > 0 ? 0 : 316
                    }).Id;
                }

                BookImportFileResult Apply() => batch
                    ? context.Sut.ImportFilesAsync(new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>
                    {
                        (observed, context.TargetEdition.Id, null)
                    }, context.Book.Id).GetAwaiter().GetResult().Single()
                    : context.Sut.ImportExistingFileAsync(observed, context.Book.Id, context.TargetEdition.Id, null, null)
                        .GetAwaiter().GetResult();

                var result = Apply();
                var stored = repository.GetFileWithPath(path);
                var expectedId = cachedId > 0 ? cachedId.Value : existingState > 0 ? 316 : 0;
                Assert.Multiple(() =>
                {
                    Assert.That(result.Outcome, Is.EqualTo(existingState == 2 ? ImportOutcome.AlreadyLinked : ImportOutcome.Imported));
                    Assert.That(stored.CalibreId, Is.EqualTo(expectedId));
                    Assert.That(stored.EditionId, Is.EqualTo(context.TargetEdition.Id));
                    Assert.That(result.BookFileId, Is.EqualTo(stored.Id));
                    if (initialId > 0)
                    {
                        Assert.That(stored.Id, Is.EqualTo(initialId));
                        Assert.That(stored.DateAdded, Is.EqualTo(modified));
                    }
                });

                var updatedEvents = context.Events.Events.OfType<BookFileUpdatedEvent>().Count();
                Assert.That(Apply().Outcome, Is.EqualTo(ImportOutcome.AlreadyLinked));
                Assert.That(repository.All(), Has.Count.EqualTo(1));
                Assert.That(repository.GetFileWithPath(path).CalibreId, Is.EqualTo(expectedId));
                if (!batch)
                {
                    Assert.That(context.Events.Events.OfType<BookFileUpdatedEvent>().Count(), Is.EqualTo(updatedEvents));
                }

                Assert.That(context.Disk.GetFileSizeCalls, Is.Zero);
                Assert.That(context.Disk.FileGetLastWriteCalls, Is.Zero);
            });
        }

        [Test]
        public async System.Threading.Tasks.Task track_in_place_copies_calibre_identity_from_the_shared_proxy_cache()
        {
            var context = CreateContext();
            var path = @"C:\books\Author\Book\Book.epub".AsOsAgnostic();
            var modified = DateTime.UtcNow;
            context.Disk.Files[path] = (100, modified);
            context.CacheManager.GetCache<CalibreBook>(typeof(CalibreProxy)).Set(path, new CalibreBook { Id = 314 });

            var results = await context.Sut.ImportFilesAsync(
                new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>
                {
                    (new DiscoveredFileWithMetadata { Path = path, Size = 100, Modified = modified }, context.TargetEdition.Id, null)
                },
                context.Book.Id);

            Assert.That(results.Single().Outcome, Is.EqualTo(ImportOutcome.Imported));
            Assert.That(context.MediaFiles.Stored(path)?.CalibreId, Is.EqualTo(314));
        }

        [Test]
        public async System.Threading.Tasks.Task track_in_place_repairs_cached_calibre_identity_for_linked_and_relinked_rows()
        {
            var context = CreateContext();
            var unchangedPath = @"C:\books\Author\Book 1\Book.epub".AsOsAgnostic();
            var relinkedPath = @"C:\books\Author\Book 2\Book.epub".AsOsAgnostic();
            var modified = DateTime.UtcNow;
            context.Disk.Files[unchangedPath] = (100, modified);
            context.Disk.Files[relinkedPath] = (100, modified);
            context.MediaFiles.Seed(new BookFile
            {
                Id = 101,
                Path = unchangedPath,
                EditionId = context.TargetEdition.Id,
                Part = 1,
                PartCount = 1,
                Size = 100,
                Modified = modified,
                MediaType = "ebook"
            });
            context.MediaFiles.Seed(new BookFile
            {
                Id = 102,
                Path = relinkedPath,
                EditionId = 0,
                Part = 1,
                PartCount = 1,
                Size = 100,
                Modified = modified,
                MediaType = "ebook"
            });
            var cache = context.CacheManager.GetCache<CalibreBook>(typeof(CalibreProxy));
            cache.Set(unchangedPath, new CalibreBook { Id = 314 });
            cache.Set(relinkedPath, new CalibreBook { Id = 315 });

            var results = await context.Sut.ImportFilesAsync(
                new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>
                {
                    (new DiscoveredFileWithMetadata { Path = unchangedPath, Size = 100, Modified = modified }, context.TargetEdition.Id, null),
                    (new DiscoveredFileWithMetadata { Path = relinkedPath, Size = 100, Modified = modified }, context.TargetEdition.Id, null)
                },
                context.Book.Id);

            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(results.Single(result => result.Path == unchangedPath).Outcome, Is.EqualTo(ImportOutcome.AlreadyLinked));
            Assert.That(results.Single(result => result.Path == relinkedPath).Outcome, Is.EqualTo(ImportOutcome.Imported));
            Assert.That(context.MediaFiles.Stored(unchangedPath)?.CalibreId, Is.EqualTo(314));
            Assert.That(context.MediaFiles.Stored(relinkedPath)?.CalibreId, Is.EqualTo(315));
            Assert.That(context.MediaFiles.UpdateCalls, Is.EqualTo(2));
        }

        [Test]
        public async System.Threading.Tasks.Task track_in_place_preserves_existing_calibre_identity_when_cache_misses()
        {
            var context = CreateContext();
            var path = @"C:\books\Author\Book\Book.epub".AsOsAgnostic();
            var modified = DateTime.UtcNow;
            context.Disk.Files[path] = (100, modified);
            context.MediaFiles.Seed(new BookFile
            {
                Id = 103,
                Path = path,
                EditionId = context.TargetEdition.Id,
                Part = 1,
                PartCount = 1,
                Size = 100,
                Modified = modified,
                MediaType = "ebook",
                CalibreId = 316
            });

            var results = await context.Sut.ImportFilesAsync(
                new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>
                {
                    (new DiscoveredFileWithMetadata { Path = path, Size = 100, Modified = modified }, context.TargetEdition.Id, null)
                },
                context.Book.Id);

            Assert.That(results.Single().Outcome, Is.EqualTo(ImportOutcome.AlreadyLinked));
            Assert.That(context.MediaFiles.Stored(path)?.CalibreId, Is.EqualTo(316));
            Assert.That(context.MediaFiles.UpdateCalls, Is.Zero);
        }

        [Test]
        public async System.Threading.Tasks.Task track_in_place_returns_one_result_per_path_when_part_of_a_batch_disappears()
        {
            var context = CreateContext();
            var present = @"C:\books\Author\Book\Disc 1.epub".AsOsAgnostic();
            var missing = @"C:\books\Author\Book\Disc 2.epub".AsOsAgnostic();
            context.Disk.Files[present] = (100, DateTime.UtcNow);

            var results = await context.Sut.ImportFilesAsync(
                new List<(string Path, int? EditionId, Dictionary<string, List<string>> Tags, int? DurationSeconds)>
                {
                    (present, context.TargetEdition.Id, new Dictionary<string, List<string>>(), null),
                    (missing, context.TargetEdition.Id, new Dictionary<string, List<string>>(), null)
                },
                context.Book.Id);

            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(results.Single(result => result.Path == present).Outcome, Is.EqualTo(ImportOutcome.Imported));
            Assert.That(results.Single(result => result.Path == missing).Outcome, Is.EqualTo(ImportOutcome.Failed));
            Assert.That(results.Single(result => result.Path == missing).ReasonCode, Is.EqualTo("FILE_MISSING_AT_APPLY"));
            Assert.That(context.MediaFiles.Stored(present)?.EditionId, Is.EqualTo(context.TargetEdition.Id));
            Assert.That(context.MediaFiles.Stored(missing), Is.Null);
        }

        [Test]
        public async System.Threading.Tasks.Task exact_identity_refreshes_changed_metadata_without_counting_a_new_import()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            var dateAdded = DateTime.UtcNow.AddYears(-1);
            var oldModified = DateTime.UtcNow.AddDays(-1);
            var observedModified = DateTime.UtcNow;
            context.Disk.Files[path] = (999, observedModified);
            context.MediaFiles.Seed(new BookFile
            {
                Id = 50,
                Path = path,
                EditionId = context.TargetEdition.Id,
                Part = 1,
                PartCount = 1,
                Size = 10,
                Modified = oldModified,
                DateAdded = dateAdded,
                CalibreId = 77,
                MediaInfo = MediaDuration.CreateMediaInfo(10),
                AllTags = new Dictionary<string, List<string>> { ["TITLE"] = new() { "stale" } }
            });

            var results = await context.Sut.ImportFilesAsync(
                new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>
                {
                    (new DiscoveredFileWithMetadata
                    {
                        Path = path,
                        Size = 999,
                        Modified = observedModified,
                        Quality = new QualityModel { Quality = Quality.EPUB },
                        AllTags = new Dictionary<string, List<string>> { ["TITLE"] = new() { "fresh" } },
                        DurationSeconds = 123
                    }, context.TargetEdition.Id, null)
                },
                context.Book.Id);

            var result = results.Single();
            var stored = context.MediaFiles.Stored(path);
            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.AlreadyLinked));
            Assert.That(context.MediaFiles.UpdateCalls, Is.EqualTo(1));
            Assert.That(stored.Size, Is.EqualTo(999));
            Assert.That(stored.Modified, Is.EqualTo(observedModified));
            Assert.That(stored.AllTags["TITLE"], Is.EqualTo(new[] { "fresh" }));
            Assert.That(stored.DurationSeconds, Is.EqualTo(123));
            Assert.That(stored.MediaInfo.Duration, Is.EqualTo(TimeSpan.FromSeconds(123)));
            Assert.That(stored.DateAdded, Is.EqualTo(dateAdded));
            Assert.That(stored.CalibreId, Is.EqualTo(77));
            Assert.That(context.Disk.GetFileSizeCalls, Is.EqualTo(0));
            Assert.That(context.Disk.FileGetLastWriteCalls, Is.EqualTo(0));
            Assert.That(context.MediaInfo.GetDurationCalls, Is.EqualTo(0));
            Assert.That(context.MediaInfo.ExtractMediaInfoCalls, Is.EqualTo(0));
            Assert.That(context.Events.Events.OfType<BookFileUpdatedEvent>().Count(), Is.EqualTo(1));
        }

        [Test]
        public async System.Threading.Tasks.Task verified_apply_persists_decision_provenance_and_clears_failure_scratchpad()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            var provenance = new MatchProvenance
            {
                DecisionId = "decision-apply",
                Mode = "Balanced",
                Route = "global/embedded_tags",
                SupportingSignals = new List<MatchSignal>
                {
                    new MatchSignal { Type = "title", Scope = "book", Field = "TITLE", Observed = "Book", Expected = "Book" }
                }
            };
            context.Disk.Files[path] = (100, DateTime.UtcNow);
            context.MediaFiles.Seed(new BookFile
            {
                Id = 53,
                Path = path,
                EditionId = 0,
                Part = 1,
                LastMatchAttempt = DateTime.UtcNow,
                MatchDetails = "NO_MATCH"
            });

            var results = await context.Sut.ImportFilesAsync(
                new List<(string Path, int? EditionId, Dictionary<string, List<string>> Tags, int? DurationSeconds, MatchProvenance Provenance)>
                {
                    (path, context.TargetEdition.Id, null, null, provenance)
                },
                context.Book.Id);

            var stored = context.MediaFiles.Stored(path);
            Assert.That(results.Single().Outcome, Is.EqualTo(ImportOutcome.Imported));
            Assert.That(stored.MatchDetails, Is.Null);
            Assert.That(stored.LastMatchAttempt, Is.Null);
            Assert.That(stored.MatchProvenance.DecisionId, Is.EqualTo("decision-apply"));
            Assert.That(stored.MatchProvenance.AuthorProviderIds, Does.Contain("hc:101"));
            Assert.That(stored.MatchProvenance.BookProviderIds, Does.Contain("hc:201"));
            Assert.That(stored.MatchProvenance.EditionProviderIds, Does.Contain("hc:301"));
            var relinkEvent = context.Events.Events.OfType<BookFileAddedEvent>().Single();
            Assert.That(relinkEvent.BookFile.Id, Is.EqualTo(stored.Id));
            Assert.That(relinkEvent.BookFile.Edition, Is.SameAs(context.TargetEdition));
            Assert.That(relinkEvent.BookFile.Edition.Book, Is.SameAs(context.Book));
            Assert.That(relinkEvent.BookFile.Author, Is.SameAs(context.Book.Author));
        }

        [Test]
        public async System.Threading.Tasks.Task singular_unmapped_relink_publishes_hydrated_added_event()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            context.Disk.Files[path] = (100, DateTime.UtcNow);
            context.MediaFiles.Seed(new BookFile { Id = 56, Path = path, EditionId = 0, Part = 1 });

            var result = await context.Sut.ImportExistingFileAsync(
                path,
                context.Book.Id,
                context.TargetEdition.Id,
                "Unknown",
                null);

            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Imported));
            var relinkEvent = context.Events.Events.OfType<BookFileAddedEvent>().Single();
            Assert.That(relinkEvent.BookFile.Id, Is.EqualTo(56));
            Assert.That(relinkEvent.BookFile.Edition, Is.SameAs(context.TargetEdition));
            Assert.That(relinkEvent.BookFile.Edition.Book, Is.SameAs(context.Book));
            Assert.That(relinkEvent.BookFile.Author, Is.SameAs(context.Book.Author));
        }

        [Test]
        public void track_batch_verifies_all_writes_with_one_bounded_path_read(
            [Values(false, true)] bool postgres, [Values(false, true)] bool existing)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var reads = new List<string>();
                var observedDatabase = InterfaceProxy.Proxy<IMainDatabase>((method, args) =>
                    method.Name == nameof(IMainDatabase.OpenConnection)
                        ? CommandObserver.Wrap(database.OpenConnection(), command => reads.Add(command.CommandText))
                        : method.Invoke(database, args));
                var context = CreateContext(observedDatabase, BookMediaType.Audiobook);
                var repository = new MediaFileRepository(database, context.Events);
                var requests = new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>();
                var modified = DateTime.UtcNow;
                for (var part = 1; part <= 64; part++)
                {
                    var path = $@"C:\books\Author\Book\part-{part:000}.mp3".AsOsAgnostic();
                    context.Disk.Files[path] = (100, modified);
                    requests.Add((new DiscoveredFileWithMetadata { Path = path, Size = 100, Modified = modified,
                        DurationSeconds = 60, Quality = new QualityModel(Quality.MP3) }, context.TargetEdition.Id, null));
                    if (existing) repository.Insert(new BookFile { Path = path, Size = 50, Modified = modified,
                        DateAdded = modified, EditionId = 0, Quality = new QualityModel(Quality.MP3), MediaInfo = new MediaInfoModel() });
                }
                reads.Clear();
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var results = context.Sut.ImportFilesAsync(requests, context.Book.Id).GetAwaiter().GetResult();
                timer.Stop();
                Assert.That(results, Has.Count.EqualTo(64));
                Assert.That(results.All(result => result.Outcome == ImportOutcome.Imported), Is.True);
                Assert.That(repository.All().Select(file => file.EditionId), Has.All.EqualTo(context.TargetEdition.Id));
                var pathReads = reads.Count(sql => sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                    (sql.Contains("\"BookFiles\".\"Path\" IN", StringComparison.OrdinalIgnoreCase) ||
                     sql.Contains("\"BookFiles\".\"Path\" = ANY", StringComparison.OrdinalIgnoreCase)));
                Assert.That(pathReads, Is.EqualTo(2), string.Join("\n", reads));
                TestContext.WriteLine($"{(postgres ? "PostgreSQL" : "SQLite")}: 64 {(existing ? "updates" : "inserts")}, path reads={pathReads}, elapsed={timer.ElapsedMilliseconds}ms");
            });
        }

        [Test]
        public async System.Threading.Tasks.Task unchanged_exact_identity_does_not_rewrite_metadata_or_provenance()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            var modified = DateTime.UtcNow;
            context.Disk.Files[path] = (999, modified);
            context.MediaFiles.Seed(new BookFile
            {
                Id = 54,
                Path = path,
                EditionId = context.TargetEdition.Id,
                Part = 1,
                PartCount = 0, // Ignored by persistence; real database materialization restores zero.
                Size = 999,
                Modified = modified,
                Quality = new QualityModel { Quality = Quality.EPUB },
                MediaType = "ebook",
                AllTags = new Dictionary<string, List<string>> { ["TITLE"] = new() { "stale" } },
                MatchProvenance = new MatchProvenance { DecisionId = "original-decision" }
            });

            var results = await context.Sut.ImportFilesAsync(
                new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>
                {
                    (new DiscoveredFileWithMetadata
                    {
                        Path = path,
                        Size = 999,
                        Modified = modified.AddMilliseconds(500),
                        AllTags = new Dictionary<string, List<string>> { ["TITLE"] = new() { "fresh" } },
                        DurationSeconds = 123
                    }, context.TargetEdition.Id,
                        new MatchProvenance { DecisionId = "decision-already", Mode = "Strict", Route = "author_scoped/embedded_tags" })
                },
                context.Book.Id);

            var stored = context.MediaFiles.Stored(path);
            Assert.That(results.Single().Outcome, Is.EqualTo(ImportOutcome.AlreadyLinked));
            Assert.That(context.MediaFiles.UpdateCalls, Is.EqualTo(0));
            Assert.That(stored.MatchProvenance.DecisionId, Is.EqualTo("original-decision"));
            Assert.That(stored.Size, Is.EqualTo(999));
            Assert.That(stored.AllTags["TITLE"], Is.EqualTo(new[] { "stale" }));
            Assert.That(context.Disk.GetFileSizeCalls, Is.EqualTo(0));
            Assert.That(context.Disk.FileGetLastWriteCalls, Is.EqualTo(0));
            Assert.That(context.MediaInfo.GetDurationCalls, Is.EqualTo(0));
            Assert.That(context.MediaInfo.ExtractMediaInfoCalls, Is.EqualTo(0));
            Assert.That(context.Events.Events, Is.Empty);
            Assert.That(context.MediaFiles.BulkPathCalls, Is.EqualTo(1));
            Assert.That(context.MediaFiles.SinglePathCalls, Is.EqualTo(0));
        }

        [Test]
        public async System.Threading.Tasks.Task changed_exact_identity_records_new_decision_and_clears_failure_scratchpad()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            var observedModified = DateTime.UtcNow;
            context.Disk.Files[path] = (999, observedModified);
            context.MediaFiles.Seed(new BookFile
            {
                Id = 55,
                Path = path,
                EditionId = context.TargetEdition.Id,
                Part = 1,
                PartCount = 1,
                Size = 10,
                Modified = observedModified.AddDays(-1),
                MatchDetails = "APPLY_FAILED:OLD",
                LastMatchAttempt = observedModified.AddDays(-1)
            });

            var results = await context.Sut.ImportFilesAsync(
                new List<(DiscoveredFileWithMetadata File, int? EditionId, MatchProvenance Provenance)>
                {
                    (new DiscoveredFileWithMetadata
                    {
                        Path = path,
                        Size = 999,
                        Modified = observedModified,
                        AllTags = new Dictionary<string, List<string>> { ["TITLE"] = new() { "fresh" } },
                        DurationSeconds = 123
                    }, context.TargetEdition.Id,
                        new MatchProvenance { DecisionId = "decision-refreshed", Mode = "Strict", Route = "author_scoped/embedded_tags" })
                },
                context.Book.Id);

            var stored = context.MediaFiles.Stored(path);
            Assert.That(results.Single().Outcome, Is.EqualTo(ImportOutcome.AlreadyLinked));
            Assert.That(stored.MatchProvenance.DecisionId, Is.EqualTo("decision-refreshed"));
            Assert.That(stored.MatchDetails, Is.Null);
            Assert.That(stored.LastMatchAttempt, Is.Null);
            Assert.That(context.MediaFiles.UpdateCalls, Is.EqualTo(1));
        }

        [Test]
        public async System.Threading.Tasks.Task singular_apply_rejects_a_path_already_linked_to_another_edition()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            var otherEdition = new Edition { Id = 21, BookId = context.Book.Id, Book = context.Book, Title = context.Book.Title, IsEbook = true };
            context.Editions.Editions.Add(otherEdition);
            var modified = DateTime.UtcNow;
            context.Disk.Files[path] = (100, modified);
            context.MediaFiles.Seed(new BookFile { Id = 51, Path = path, EditionId = otherEdition.Id, Part = 1, CalibreId = 316, Size = 100, Modified = modified });
            context.CacheManager.GetCache<CalibreBook>(typeof(CalibreProxy)).Set(path, new CalibreBook { Id = 314 });
            var rejectedProvenance = new MatchProvenance { DecisionId = "must-not-persist-unmapped" };

            var result = await context.Sut.ImportExistingFileAsync(
                path,
                context.Book.Id,
                context.TargetEdition.Id,
                "Unknown",
                null,
                null,
                rejectedProvenance);

            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Unmapped));
            Assert.That(result.ReasonCode, Is.EqualTo("PATH_LINKED_TO_DIFFERENT_EDITION"));
            Assert.That(context.MediaFiles.UpdateCalls, Is.EqualTo(0));
            Assert.That(context.MediaFiles.Stored(path).EditionId, Is.EqualTo(otherEdition.Id));
            Assert.That(context.MediaFiles.Stored(path).CalibreId, Is.EqualTo(316));
            Assert.That(context.MediaFiles.Stored(path).MatchProvenance, Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async System.Threading.Tasks.Task singular_apply_records_a_changed_file_that_stays_linked_to_another_edition(bool changed)
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            var storedModified = new DateTime(2026, 7, 9, 12, 0, 0, DateTimeKind.Utc);
            var observedModified = changed ? storedModified.AddDays(1) : storedModified;
            var observedSize = changed ? 999L : 100L;
            var otherEdition = new Edition { Id = 21, BookId = context.Book.Id, Book = context.Book, Title = context.Book.Title, IsEbook = true };
            context.Editions.Editions.Add(otherEdition);
            context.Disk.Files[path] = (observedSize, observedModified);
            context.MediaFiles.Seed(new BookFile
            {
                Id = 53,
                Path = path,
                EditionId = otherEdition.Id,
                Part = 2,
                PartCount = 3,
                MediaType = "audiobook",
                Size = 100,
                Modified = storedModified,
                Quality = new QualityModel { Quality = Quality.PDF },
                AllTags = new Dictionary<string, List<string>> { ["TITLE"] = new() { "stale" } },
                DurationSeconds = 45,
                MediaInfo = new MediaInfoModel { Duration = TimeSpan.FromSeconds(45) },
                MatchProvenance = new MatchProvenance { DecisionId = "original" }
            });

            var file = new DiscoveredFileWithMetadata
            {
                Path = path,
                Size = observedSize,
                Modified = observedModified,
                Quality = new QualityModel { Quality = Quality.EPUB },
                AllTags = new Dictionary<string, List<string>> { ["TITLE"] = new() { "fresh" } },
                DurationSeconds = 123
            };

            var result = await context.Sut.ImportExistingFileAsync(
                file,
                context.Book.Id,
                context.TargetEdition.Id,
                "Unknown",
                new MatchProvenance { DecisionId = "refused" });

            var stored = context.MediaFiles.Stored(path);
            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Unmapped));
            Assert.That(result.ReasonCode, Is.EqualTo("PATH_LINKED_TO_DIFFERENT_EDITION"));
            Assert.That(context.MediaFiles.UpdateCalls, Is.EqualTo(changed ? 1 : 0));
            Assert.That(MediaFileFreshness.IsUnchanged(stored, observedSize, observedModified), Is.True, "the next scan should skip this file");
            Assert.That(stored.Quality.Quality, Is.EqualTo(changed ? Quality.EPUB : Quality.PDF));
            Assert.That(stored.AllTags["TITLE"], Is.EqualTo(new[] { changed ? "fresh" : "stale" }));
            Assert.That(stored.DurationSeconds, Is.EqualTo(changed ? 123 : 45));
            Assert.That(stored.MediaInfo.Duration, Is.EqualTo(TimeSpan.FromSeconds(changed ? 123 : 45)));
            Assert.That(context.Events.Events.OfType<BookFileUpdatedEvent>().Count(), Is.EqualTo(changed ? 1 : 0));
            Assert.That(stored.EditionId, Is.EqualTo(otherEdition.Id));
            Assert.That(stored.Part, Is.EqualTo(2));
            Assert.That(stored.PartCount, Is.EqualTo(3));
            Assert.That(stored.MediaType, Is.EqualTo("audiobook"));
            Assert.That(stored.MatchProvenance.DecisionId, Is.EqualTo("original"));
        }

        [Test]
        public async System.Threading.Tasks.Task applied_update_is_failed_when_the_persisted_postcondition_does_not_hold()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            context.Disk.Files[path] = (100, DateTime.UtcNow);
            context.MediaFiles.Seed(new BookFile { Id = 52, Path = path, EditionId = 0, Part = 1 });
            context.MediaFiles.IgnoreUpdates = true;
            var failedProvenance = new MatchProvenance { DecisionId = "must-not-persist-failed" };

            var result = await context.Sut.ImportExistingFileAsync(
                path,
                context.Book.Id,
                context.TargetEdition.Id,
                "Unknown",
                null,
                null,
                failedProvenance);

            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Failed));
            Assert.That(result.ReasonCode, Is.EqualTo("APPLY_POSTCONDITION_EDITION_MISMATCH"));
            Assert.That(context.Editions.MonitoredSelections, Is.Empty);
            Assert.That(context.Events.Events, Is.Empty);
            Assert.That(context.MediaFiles.Stored(path).MatchProvenance, Is.Null);
        }

        [Test]
        public async System.Threading.Tasks.Task explicit_unknown_edition_does_not_fall_back_to_the_default_edition()
        {
            var context = CreateContext();
            var path = "/books/Author/Book/Book.epub";
            context.Disk.Files[path] = (100, DateTime.UtcNow);

            var results = await context.Sut.ImportFilesAsync(
                new List<(string Path, int? EditionId, Dictionary<string, List<string>> Tags, int? DurationSeconds)>
                {
                    (path, 999, null, null)
                },
                context.Book.Id);

            Assert.That(results.Single().Outcome, Is.EqualTo(ImportOutcome.Unmapped));
            Assert.That(results.Single().ReasonCode, Is.EqualTo("EDITION_NOT_FOUND_FOR_BOOK_AT_APPLY"));
            Assert.That(context.MediaFiles.Stored(path), Is.Null);
        }

        [Test]
        public async System.Threading.Tasks.Task singular_new_file_refuses_to_replace_a_different_pinned_edition()
        {
            var context = CreateContext();
            context.Book.AnyEditionOk = false;
            context.TargetEdition.ManualAdd = true;
            var matchedEdition = new Edition { Id = 21, BookId = context.Book.Id, Book = context.Book, Title = "Book - Other Edition", IsEbook = true };
            context.Editions.Editions.Add(matchedEdition);
            var path = "/books/Author/Book/Other.epub";
            context.Disk.Files[path] = (100, DateTime.UtcNow);

            var result = await context.Sut.ImportExistingFileAsync(path, context.Book.Id, matchedEdition.Id, "Unknown", null);

            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Unmapped));
            Assert.That(result.ReasonCode, Is.EqualTo("PINNED_EDITION_DESTINATION_CONFLICT"));
            Assert.That(context.MediaFiles.Stored(path), Is.Null);
            Assert.That(context.Editions.MonitoredSelections, Is.Empty);
            Assert.That(context.TargetEdition.Monitored, Is.True);
            Assert.That(context.TargetEdition.ManualAdd, Is.True);
        }

        [Test]
        public async System.Threading.Tasks.Task singular_unmapped_relink_refuses_to_replace_a_different_pinned_edition()
        {
            var context = CreateContext();
            context.Book.AnyEditionOk = false;
            context.TargetEdition.ManualAdd = true;
            var matchedEdition = new Edition { Id = 21, BookId = context.Book.Id, Book = context.Book, Title = "Book - Other Edition", IsEbook = true };
            context.Editions.Editions.Add(matchedEdition);
            var path = "/books/Author/Book/Other.epub";
            context.Disk.Files[path] = (100, DateTime.UtcNow);
            context.MediaFiles.Seed(new BookFile { Id = 60, Path = path, EditionId = 0, Part = 1 });

            var result = await context.Sut.ImportExistingFileAsync(path, context.Book.Id, matchedEdition.Id, "Unknown", null);

            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Unmapped));
            Assert.That(result.ReasonCode, Is.EqualTo("PINNED_EDITION_DESTINATION_CONFLICT"));
            Assert.That(context.MediaFiles.Stored(path).EditionId, Is.EqualTo(0));
            Assert.That(context.MediaFiles.UpdateCalls, Is.EqualTo(0));
            Assert.That(context.Editions.MonitoredSelections, Is.Empty);
            Assert.That(context.TargetEdition.ManualAdd, Is.True);
        }

        [Test]
        public async System.Threading.Tasks.Task batch_track_in_place_refuses_to_replace_a_different_pinned_edition()
        {
            var context = CreateContext();
            context.Book.AnyEditionOk = false;
            context.TargetEdition.ManualAdd = true;
            var matchedEdition = new Edition { Id = 21, BookId = context.Book.Id, Book = context.Book, Title = "Book - Other Edition", IsEbook = true };
            context.Editions.Editions.Add(matchedEdition);
            var path = "/books/Author/Book/Other.epub";
            context.Disk.Files[path] = (100, DateTime.UtcNow);

            var results = await context.Sut.ImportFilesAsync(
                new List<(string Path, int? EditionId, Dictionary<string, List<string>> Tags, int? DurationSeconds)>
                {
                    (path, matchedEdition.Id, null, null)
                },
                context.Book.Id);

            Assert.That(results.Single().Outcome, Is.EqualTo(ImportOutcome.Unmapped));
            Assert.That(results.Single().ReasonCode, Is.EqualTo("PINNED_EDITION_DESTINATION_CONFLICT"));
            Assert.That(context.MediaFiles.AddManyCalls, Is.EqualTo(0));
            Assert.That(context.Editions.MonitoredSelections, Is.Empty);
            Assert.That(context.TargetEdition.ManualAdd, Is.True);
        }

        [Test]
        public async System.Threading.Tasks.Task unpinned_book_still_switches_to_the_edition_that_received_the_file()
        {
            var context = CreateContext();
            context.Book.AnyEditionOk = true;
            var matchedEdition = new Edition { Id = 21, BookId = context.Book.Id, Book = context.Book, Title = "Book - Other Edition", IsEbook = true };
            context.Editions.Editions.Add(matchedEdition);
            var path = "/books/Author/Book/Other.epub";
            context.Disk.Files[path] = (100, DateTime.UtcNow);

            var result = await context.Sut.ImportExistingFileAsync(path, context.Book.Id, matchedEdition.Id, "Unknown", null);

            Assert.That(result.Outcome, Is.EqualTo(ImportOutcome.Imported));
            Assert.That(context.MediaFiles.Stored(path)?.EditionId, Is.EqualTo(matchedEdition.Id));
            Assert.That(context.Editions.MonitoredSelections.Select(edition => edition.Id), Is.EqualTo(new[] { matchedEdition.Id }));
            Assert.That(context.TargetEdition.Monitored, Is.False);
            Assert.That(matchedEdition.Monitored, Is.True);
        }
    }
}
