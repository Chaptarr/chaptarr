using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using Chaptarr.Api.V1.Books;
using Chaptarr.Core.Test.Common;
using Chaptarr.Http.ErrorManagement;
using Chaptarr.Http.REST;
using Chaptarr.Http.Middleware;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NLog.Config;
using NLog.Targets;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.AuthorStats;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Validation;

using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Api
{
    [TestFixture]
    public class BookInventoryEditionQueriesFixture
    {
        [TestCase(false)]
        [TestCase(true)]
        public void list_sql_should_skip_chapters_but_leave_edition_detail_intact(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var book = library.AddBook(BookMediaType.Audiobook, "audio");
                var edition = library.AddEdition(book, "Selected");
                var detail = library.Editions.Get(edition.Id).ToResource();

                Assert.That(detail.Chapters.Single().Title, Is.EqualTo("Opening"));
                Assert.That(detail.ReviewCount, Is.EqualTo(42));

                // A mapped SELECT * would throw on the deliberately malformed JSON, even
                // if the caller subsequently discarded Chapters.
                using var connection = database.OpenConnection();
                connection.Execute(@"UPDATE ""Editions"" SET ""Chapters"" = 'not JSON' WHERE ""Id"" = @Id", new { edition.Id });
                var item = library.Editions.GetMonitoredEditionsForBookList(new[] { book.Id }).Single();

                Assert.Multiple(() =>
                {
                    Assert.That(item.Id, Is.EqualTo(edition.Id));
                    Assert.That(item.Chapters, Is.Empty);
                    Assert.That(item.ReviewCount, Is.EqualTo(detail.ReviewCount));
                    Assert.That(item.Title, Is.EqualTo(detail.Title));
                });
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void list_sql_should_not_hydrate_other_books_or_unmonitored_editions(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audio = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook");
                var noSelection = library.AddBook(BookMediaType.Ebook, "no-selection");
                var outside = library.AddBook(BookMediaType.Ebook, "outside");
                var selected = library.AddEdition(ebook, "Selected");
                var unwanted = new[]
                {
                    library.AddEdition(audio, "Audio").Id,
                    library.AddEdition(ebook, "Unmonitored", monitored: false).Id,
                    library.AddEdition(outside, "Outside request, same media").Id
                };

                // Ratings is intentionally still part of the projection. An unscoped
                // query that filters in memory cannot deserialize these rows successfully.
                using var connection = database.OpenConnection();
                foreach (var id in unwanted)
                {
                    connection.Execute(@"UPDATE ""Editions"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @id", new { id });
                }

                var ids = Enumerable.Range(10000, 1100).Append(ebook.Id).Append(noSelection.Id).Append(ebook.Id).ToArray();
                Assert.That(library.Editions.GetMonitoredEditionsForBookList(ids).Select(edition => edition.Id), Is.EqualTo(new[] { selected.Id }));
                Assert.That(library.Editions.GetMonitoredEditionsForBookList(Array.Empty<int>()), Is.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void list_json_should_match_legacy_for_native_and_both_facades(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audio = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook");
                var duplicate = library.AddBook(BookMediaType.Ebook, "ebook-copy");
                var noSelection = library.AddBook(BookMediaType.Ebook, "no-selection");
                var audioCopy = library.AddBook(BookMediaType.Audiobook, "audio-copy", monitored: true);
                library.AddAudiobookFile(library.AddEdition(audio, "Audio edition"));
                library.AddEdition(audioCopy, "Audio copy");
                var selected = library.AddEdition(ebook, "Ebook edition");
                library.AddEdition(duplicate, "Copy edition");
                library.AddEdition(noSelection, "Unmonitored edition", monitored: false);

                using (var connection = database.OpenConnection())
                {
                    connection.Execute(@"UPDATE ""Editions"" SET ""ProviderIds"" = @aliases WHERE ""Id"" = @Id",
                        new { aliases = "{\"edition\":[\"gr:12345\"]}", selected.Id });
                }
                library.AddEbookFile(selected);

                var old = library.CreateController(legacy: true);
                var reversed = library.CreateController(legacy: true, reverseScopedBooks: true);
                var current = library.CreateController(legacy: false);
                foreach (var (dialect, mediaType) in new[]
                {
                    ((string)null, (string)null), (null, "ebook"), (null, "audiobook"),
                    ("hc", "ebook"), ("hc", "audiobook"), ("gr", "ebook"), ("gr", "audiobook")
                })
                {
                    foreach (var controller in new[] { old, reversed, current })
                    {
                        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
                        if (dialect != null)
                        {
                            controller.HttpContext.Items[ReadarrFacadeContext.ItemKey] = new ReadarrFacadeContext(dialect, mediaType, "/" + mediaType);
                        }
                    }

                    foreach (var include in new[] { null, "author", "overview", "links", "all" })
                    {
                        var expected = old.GetBooks(null, null, null, mediaType: mediaType, include: include);
                        var actual = current.GetBooks(null, null, null, mediaType: mediaType, include: include);
                        // The unpaged scoped query has no SQL ordering contract. Compare every
                        // field and the multiplicity of local rows, not the incidental row order.
                        var context = $"{dialect ?? "native"}/{mediaType ?? "all"}: include={include}";
                        if (mediaType == null)
                        {
                            Assert.That(STJson.ToJson(actual), Is.EqualTo(STJson.ToJson(expected)), context);
                        }
                        else
                        {
                            var reverse = reversed.GetBooks(null, null, null, mediaType: mediaType, include: include);
                            Assert.That(reverse.Select(book => book.Id), Is.EqualTo(expected.Select(book => book.Id).Reverse()));
                            Assert.That(STJson.ToJson(actual.OrderBy(book => book.Id)), Is.EqualTo(STJson.ToJson(expected.OrderBy(book => book.Id))), context);
                            Assert.That(STJson.ToJson(reverse.OrderBy(book => book.Id)), Is.EqualTo(STJson.ToJson(expected.OrderBy(book => book.Id))), context);

                            var owned = mediaType == "ebook" ? ebook : audio;
                            var copy = mediaType == "ebook" ? duplicate : audioCopy;
                            var expectedIds = mediaType == "ebook"
                                ? new[] { ebook.Id, duplicate.Id, noSelection.Id }
                                : new[] { audio.Id, audioCopy.Id };
                            Assert.That(actual.Select(book => book.Id), Is.EquivalentTo(expectedIds));
                            foreach (var rows in new[] { actual, expected, reverse })
                            {
                                var ownedResource = rows.Single(book => book.Id == owned.Id);
                                var copyResource = rows.Single(book => book.Id == copy.Id);
                                Assert.That(ownedResource.HardcoverBookId, Is.EqualTo(copyResource.HardcoverBookId).And.EqualTo("hc:5001"));
                                Assert.That(ownedResource.Statistics.BookFileCount, Is.EqualTo(1));
                                Assert.That(copyResource.Statistics.BookFileCount, Is.Zero);
                                if (dialect != null)
                                {
                                    Assert.That(ownedResource.Statistics.PercentOfBooks, Is.EqualTo(100));
                                    Assert.That(copyResource.Statistics.PercentOfBooks, Is.Zero);
                                }
                            }
                        }
                        if (mediaType == "ebook")
                        {
                            Assert.That(actual.Select(book => book.Id), Does.Contain(noSelection.Id));
                            var resource = actual.Single(book => book.Id == ebook.Id);
                            Assert.That(resource.ReleaseDate, Is.EqualTo(selected.ReleaseDate));
                            Assert.That(resource.Statistics.BookFileCount, Is.EqualTo(1));
                            if (dialect != null)
                            {
                                Assert.That(resource.Statistics.PercentOfBooks, Is.EqualTo(100));
                            }

                            if (dialect == "gr")
                            {
                                Assert.That(resource.ForeignEditionId, Is.EqualTo("12345"));
                            }
                        }
                    }
                }
            });
        }

        [TestCase(false, BookMediaType.Ebook)]
        [TestCase(true, BookMediaType.Ebook)]
        [TestCase(false, BookMediaType.Audiobook)]
        [TestCase(true, BookMediaType.Audiobook)]
        public void scoped_list_skips_opposite_format_rows_and_requires_a_compatible_root(bool postgres, BookMediaType media)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var format = media == BookMediaType.Ebook ? "ebook" : "audiobook";
                var opposite = media == BookMediaType.Ebook ? BookMediaType.Audiobook : BookMediaType.Ebook;
                var folder = media == BookMediaType.Ebook ? FolderType.Ebook : FolderType.Audiobook;
                var otherFolder = media == BookMediaType.Ebook ? FolderType.Audiobook : FolderType.Ebook;
                var outside = library.AddBook(opposite, "outside");
                using var connection = database.OpenConnection();
                void Poison(Book book) => connection.Execute(@"UPDATE ""Books"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @Id", new { book.Id });

                Poison(outside);
                var outsideEdition = library.AddEdition(outside, "Outside edition");
                connection.Execute(@"UPDATE ""Editions"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @Id", new { outsideEdition.Id });
                var mixed = library.CreateController(legacy: false);
                Assert.That(mixed.GetBooks(null, null, null, mediaType: format), Is.Empty);
                Assert.That(Assert.Throws<DataException>(() => library.CreateController(legacy: true).GetBooks(null, null, null, mediaType: format)).Message,
                    Does.Contain("Ratings"), "The old fully hydrated scan must fail on the discarded row.");
                Assert.That(Assert.Throws<DataException>(() => mixed.GetBooks(null, null, null)).Message, Does.Contain("Ratings"));

                var selected = library.AddBook(media, "selected");
                library.AddEdition(selected, "Selected edition");
                var compatible = library.CreateController(legacy: false, folderTypes: new[] { folder });
                Assert.That(compatible.GetBooks(null, null, null, mediaType: format).Single().Id, Is.EqualTo(selected.Id));
                Assert.That(mixed.GetBooks(null, null, null, mediaType: format).Single().Id, Is.EqualTo(selected.Id));

                // A poisoned row IN the selected format proves the empty-root guard
                // returns before the book read, not only before mapping the result.
                Poison(selected);
                foreach (var folders in new[] { Array.Empty<FolderType>(), new[] { otherFolder } })
                {
                    var unavailable = library.CreateController(legacy: false, folderTypes: folders);
                    Assert.That(unavailable.GetBooks(null, null, null, mediaType: format), Is.Empty);
                }

                Assert.That(Assert.Throws<DataException>(() => compatible.GetBooks(null, null, null, mediaType: format)).Message, Does.Contain("Ratings"));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void formatless_and_author_scoped_lists_keep_their_existing_contracts(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audio = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook");
                var unrelated = library.AddBook(BookMediaType.Ebook, "unrelated", authorId: library.AddAuthor("other-author", "hc:9002").Id);
                library.AddAudiobookFile(library.AddEdition(audio, "Audio edition"));
                library.AddEdition(audio, "Unmonitored edition", monitored: false);
                library.AddEdition(ebook, "Ebook edition");
                var controllers = library.CreateControllers(legacy: false);
                var noRoots = library.CreateController(legacy: false, folderTypes: Array.Empty<FolderType>());
                var expectedIds = new[] { audio.Id, ebook.Id, unrelated.Id };
                Assert.That(noRoots.GetBooks(null, null, null).Select(book => book.Id), Is.EquivalentTo(expectedIds));
                Assert.That(noRoots.GetBooks(null, null, null, mediaType: "all").Select(book => book.Id), Is.EquivalentTo(expectedIds));
                var invalid = Assert.Throws<BadRequestException>(() => controllers.Books.GetBooks(null, null, null, mediaType: "legacy-other"));
                Assert.That(StatusFor(invalid), Is.EqualTo(400));
                Assert.That(controllers.Books.GetBooks(audio.AuthorId, null, null, mediaType: " EBOOK ").Single().Id, Is.EqualTo(ebook.Id));
                Assert.That(controllers.Books.GetBooks(audio.AuthorId, null, null).Select(book => book.Id), Is.EquivalentTo(new[] { audio.Id, ebook.Id }));
                Assert.That(noRoots.GetBooks(audio.AuthorId, null, null, mediaType: "audiobook"), Is.Empty);

                var rich = controllers.Service.GetBooksForDisplay(audio.AuthorId, "audiobook").Single();
                Assert.That(rich.Id, Is.EqualTo(audio.Id));
                Assert.That(rich.Editions.Count, Is.EqualTo(2));
                Assert.That(rich.Editions.All(edition => edition.Chapters.Single().Title == "Opening"), Is.True);
                Assert.That(rich.BookFiles.Count, Is.EqualTo(1));

                using var connection = database.OpenConnection();
                connection.Execute(@"UPDATE ""Books"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @Id", new { audio.Id });
                foreach (var folders in new[] { Array.Empty<FolderType>(), new[] { FolderType.Ebook } })
                {
                    var unavailable = library.CreateController(legacy: false, folderTypes: folders);
                    Assert.That(unavailable.GetBooks(audio.AuthorId, null, null, mediaType: "audiobook"), Is.Empty);
                    var missing = Assert.Throws<ModelNotFoundException>(() => unavailable.GetBooks(int.MaxValue, null, null, mediaType: "audiobook"));
                    Assert.That(StatusFor(missing), Is.EqualTo(404));
                }

                Assert.That(Assert.Throws<DataException>(() => controllers.Books.GetBooks(audio.AuthorId, null, null, mediaType: "audiobook")).Message,
                    Does.Contain("Ratings"));
            });

            static int StatusFor(Exception error)
            {
                var context = new DefaultHttpContext();
                using var body = new MemoryStream();
                context.Response.Body = body;
                context.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature { Error = error, Path = "/api/v1/book" });
                new ChaptarrErrorPipeline(LogManager.GetCurrentClassLogger()).HandleException(context).GetAwaiter().GetResult();
                return context.Response.StatusCode;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void list_should_log_prepared_resources_at_info_with_the_effective_media_type(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audiobook = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook-owned");
                var unowned = library.AddBook(BookMediaType.Ebook, "ebook-unowned");
                library.AddEbookFile(library.AddEdition(ebook, "Owned edition"));

                using var logFactory = new LogFactory();
                var logTarget = new MemoryTarget { Layout = "${level}|${message}" };
                var config = new LoggingConfiguration();
                config.AddRule(LogLevel.Info, LogLevel.Fatal, logTarget);
                logFactory.Configuration = config;

                InvalidOperationException mappingFailure = null;
                var covers = Proxy<IMapCoversToLocal>((_, _) => mappingFailure == null ? null : throw mappingFailure);
                var controller = library.CreateController(legacy: false, logger: logFactory.GetLogger(nameof(BookController)), covers: covers);
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

                void AssertPrepared(string mediaType, string expectedScope, bool? monitored, params int[] expectedIds)
                {
                    logTarget.Logs.Clear();
                    var result = controller.GetBooks(null, null, null, mediaType: mediaType, monitored: monitored);
                    Assert.That(result.Select(book => book.Id), Is.EquivalentTo(expectedIds));
                    Assert.That(logTarget.Logs.Single(), Does.Match(
                        $@"^Info\|\[API-PERFORMANCE\] General book inventory prepared: mediaType={expectedScope}, resultCount={result.Count}, preparationMs=\d+$"));
                }

                AssertPrepared(null, "all", null, audiobook.Id, ebook.Id, unowned.Id);
                controller.HttpContext.Items[ReadarrFacadeContext.ItemKey] = new ReadarrFacadeContext("hc", "audiobook", "/audiobook");
                AssertPrepared("all", "all", null, audiobook.Id, ebook.Id, unowned.Id);
                AssertPrepared(" EBOOK ", "ebook", true, ebook.Id);

                logTarget.Logs.Clear();
                mappingFailure = new InvalidOperationException("Injected cover mapping failure");
                Assert.That(Assert.Throws<InvalidOperationException>(() => controller.GetBooks(null, null, null, mediaType: "ebook")), Is.SameAs(mappingFailure));
                Assert.That(logTarget.Logs, Is.Empty);
            });
        }

        private sealed class LegacyListBookRepository(IMainDatabase database, IEventAggregator events, bool reverse) : BookRepository(database, events), IBookRepository
        {
            List<Book> IBookRepository.GetBooksByMediaType(BookMediaType mediaType)
            {
                var books = All().Where(book => book.MediaType == mediaType).ToList();
                if (reverse)
                {
                    books.Reverse();
                }

                return books;
            }
        }

        private sealed class Library
        {
            private readonly IMainDatabase _database;
            private readonly Logger _logger = LogManager.GetCurrentClassLogger();
            private readonly IEventAggregator _events = Proxy<IEventAggregator>((_, _) => null);
            private readonly AuthorRepository _authors;
            private readonly BookRepository _books;
            private readonly Author _author;
            internal readonly EditionRepository Editions;

            public Library(IMainDatabase database)
            {
                _database = database;
                _authors = new AuthorRepository(database, _events, _logger);
                _books = new BookRepository(database, _events);
                Editions = new EditionRepository(database, _events);
                _author = _authors.Insert(new Author
                {
                    Name = "Fixture Author", CleanName = "fixtureauthor", SortNameLastFirst = "Author, Fixture",
                    TitleSlug = "fixture-author", Path = "/fixtures", Added = DateTime.UtcNow, HardcoverAuthorId = "hc:9001"
                });
            }

            public Author AddAuthor(string name, string providerId) => _authors.Insert(new Author
            {
                Name = name, CleanName = name, SortNameLastFirst = name, TitleSlug = name, Path = "/fixtures/" + name,
                Added = DateTime.UtcNow, HardcoverAuthorId = providerId
            });

            public Book AddBook(BookMediaType media, string slug, string title = null, bool monitored = false, int? authorId = null) => _books.Insert(new Book
            {
                AuthorId = authorId ?? _author.Id, Title = title ?? slug, CleanTitle = title ?? slug, TitleSlug = slug, HardcoverBookId = "hc:5001",
                MediaType = media, Added = DateTime.UtcNow, ReleaseDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Overview = "Book overview", AnyEditionOk = true, AudiobookMonitored = media == BookMediaType.Audiobook && monitored
            });

            public Edition AddEdition(Book book, string title, bool monitored = true) => Editions.Insert(new Edition
            {
                BookId = book.Id, Title = title, TitleSlug = book.TitleSlug + "-" + title,
                ForeignEditionId = "hc:edition:" + book.Id, HardcoverEditionId = book.Id.ToString(),
                Monitored = monitored, ReleaseDate = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Overview = "Edition overview", PageCount = 101, ReviewCount = 42,
                Chapters = new List<EditionChapter> { new EditionChapter { Title = "Opening" } },
                NarratorNames = new List<string> { "Fixture Narrator" }
            });

            public void AddEbookFile(Edition edition) => AddFile(edition, "ebook", "epub");
            public void AddAudiobookFile(Edition edition) => AddFile(edition, "audiobook", "m4b");

            private void AddFile(Edition edition, string mediaType, string extension) => new MediaFileRepository(_database, _events).Insert(new BookFile
            {
                EditionId = edition.Id, Path = "/fixtures/owned." + extension, Size = 123, MediaType = mediaType,
                DateAdded = DateTime.UtcNow, Modified = DateTime.UtcNow, Quality = new QualityModel(), MediaInfo = new MediaInfoModel()
            });

            public BookController CreateController(bool legacy, Logger logger = null, IMapCoversToLocal covers = null,
                FolderType[] folderTypes = null, bool reverseScopedBooks = false)
                => CreateControllers(legacy, logger, covers, folderTypes, reverseScopedBooks).Books;

            public (BookController Books, BookService Service) CreateControllers(bool legacy, Logger logger = null,
                IMapCoversToLocal covers = null, FolderType[] folderTypes = null, bool reverseScopedBooks = false)
            {
                var authors = Proxy<IAuthorService>((method, args) => method.Name switch
                {
                    nameof(IAuthorService.GetAllAuthors) => _authors.All().ToList(),
                    nameof(IAuthorService.GetAuthor) => _authors.Get((int)args[0]),
                    _ => throw new AssertionException(method.Name)
                });
                var roots = Proxy<IRootFolderService>((method, _) => method.Name == nameof(IRootFolderService.All)
                    ? (folderTypes ?? new[] { FolderType.Mixed }).Select(type => new RootFolder { FolderType = type }).ToList()
                    : throw new AssertionException(method.Name));
                var editions = legacy
                    ? Proxy<IEditionService>((method, args) =>
                    {
                        Assert.That(method.Name, Is.EqualTo(nameof(IEditionService.GetMonitoredEditionsForBookList)));
                        var bookIds = ((IReadOnlyCollection<int>)args[0]).ToHashSet();
                        return _database.Query<Edition>("SELECT * FROM \"Editions\" WHERE \"Monitored\" = true")
                            .Where(edition => bookIds.Contains(edition.BookId)).ToList();
                    })
                    : new EditionService(Editions, _events, _logger);
                var links = new SeriesBookLinkRepository(_database, _events);
                var aliases = new ProviderAliasService(new ProviderAliasRepository(_database, _events));
                var fileRepository = new MediaFileRepository(_database, _events);
                var files = Proxy<IMediaFileService>((method, args) => method.Name == nameof(IMediaFileService.GetFilesByBooks)
                    ? fileRepository.GetFilesByBooks((List<int>)args[0])
                    : throw new AssertionException(method.Name));
                var bookRepository = legacy ? new LegacyListBookRepository(_database, _events, reverseScopedBooks) : _books;
                var books = new BookService(bookRepository, editions, _events, authors, files, roots, links, null, _logger, providerAliasService: aliases);
                return (new BookController(authors, books, null, editions, null, new SeriesBookLinkService(links),
                    new AuthorStatisticsService(new AuthorStatisticsRepository(_database), new CacheManager()),
                    null, covers ?? Proxy<IMapCoversToLocal>((_, _) => null), null, null, null, _events, roots,
                    new QualityProfileExistsValidator(new TestQualityProfileService()),
                    new MetadataProfileExistsValidator(new TestMetadataProfileService()), logger ?? _logger, providerAliasService: aliases), books);
            }
        }
    }
}
