using Chaptarr.Core.Test.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Messaging;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;

namespace Chaptarr.Core.Test.Books
{
    [TestFixture]
    public class RefreshAuthorServiceMonitoringFixture
    {
        private sealed class StubBookService : IBookService
        {
            public List<Book> GetImportListBookIdentities() => GetAllBooks();

            private readonly List<Book> _books;

            public List<List<Book>> UpdateManyCalls { get; } = new();

            public StubBookService(List<Book> books)
            {
                _books = books ?? new List<Book>();
            }

            public Book GetBook(int bookId) => _books.SingleOrDefault(b => b.Id == bookId);

            public List<Book> GetBooks(IEnumerable<int> bookIds)
            {
                if (bookIds == null)
                {
                    return new List<Book>();
                }

                var idSet = bookIds.ToHashSet();
                return _books.Where(b => idSet.Contains(b.Id)).ToList();
            }

            public List<Book> GetBooksByAuthor(int authorId, bool onlyMonitoredEditions = false) => _books;

            public void UpdateMany(List<Book> books)
            {
                UpdateManyCalls.Add(books);
            }

            public List<Book> GetNextBooksByAuthorId(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public List<Book> GetLastBooksByAuthorId(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public List<Book> GetBooksByAuthorId(int authorId) => throw new NotImplementedException();
            public List<Book> GetBooksForRefresh(int authorId, List<string> foreignIds) => throw new NotImplementedException();
            public List<Book> GetBooksByFileIds(IEnumerable<int> fileIds) => throw new NotImplementedException();
            public Book AddBook(Book newBook, bool doRefresh = true) => throw new NotImplementedException();
            public List<Book> FindBySlug(string titleSlug) => throw new NotImplementedException();
            public Book FindByTitle(int authorId, string title) => throw new NotImplementedException();
            public Book FindByTitleInexact(int authorId, string title) => throw new NotImplementedException();
            public Book FindByGoodreadsId(string goodreadsId) => throw new NotImplementedException();
            public Book FindByProviderId(string provider, string providerId) => throw new NotImplementedException();
            public Book FindByProviderId(string provider, string providerId, BookMediaType mediaType) => throw new NotImplementedException();
            public List<Book> FindAllByProviderId(string provider, string providerId, BookMediaType mediaType) => new List<Book>();
            public Book FindByISBN(string isbn) => throw new NotImplementedException();
            public Book FindByASIN(string asin) => throw new NotImplementedException();
            public List<Book> GetCandidates(int authorId, string title) => throw new NotImplementedException();
            public void DeleteBook(int bookId, bool deleteFiles, bool addImportListExclusion = false, bool applyToBothFormats = false) => throw new NotImplementedException();
            public List<Book> GetAllBooks() => throw new NotImplementedException();
            public Book UpdateBook(Book book, List<Edition> editionUpdates, string monitoredMediaType = null, System.Action<System.Data.IDbConnection, System.Data.IDbTransaction> writeRelated = null) => throw new System.NotSupportedException();
            public Book UpdateBook(Book book) => throw new NotImplementedException();
            public void SetBookMonitored(int bookId, bool monitored) => throw new NotImplementedException();
            public void SetMonitored(IEnumerable<int> ids, bool monitored) => throw new NotImplementedException();
            public void SetMonitoredForMediaType(IEnumerable<int> ids, string mediaType, bool monitored) => throw new NotImplementedException();
            public void UpdateLastSearchTime(List<Book> books) => throw new NotImplementedException();
            public PagingSpec<Book> BooksWithoutFiles(PagingSpec<Book> pagingSpec) => throw new NotImplementedException();
            public List<Book> BooksBetweenDates(DateTime start, DateTime end, bool includeUnmonitored) => throw new NotImplementedException();
            public List<Book> AuthorBooksBetweenDates(Author author, DateTime start, DateTime end, bool includeUnmonitored) => throw new NotImplementedException();
            public void InsertMany(List<Book> books) => throw new NotImplementedException();
            public void InsertMany(List<Book> books, System.Data.IDbConnection connection, System.Data.IDbTransaction transaction) => throw new NotImplementedException();
            public void DeleteMany(List<Book> books, bool filesAlreadyDeleted = false, List<NzbDrone.Core.MediaFiles.BookFile> deletedBookFiles = null) => throw new NotImplementedException();
            public void SetAddOptions(IEnumerable<Book> books) => throw new NotImplementedException();
            public List<Book> GetAuthorBooksWithFiles(Author author) => throw new NotImplementedException();
            public List<Book> GetBooksForDisplay(int? authorId = null, string mediaType = null) => throw new NotImplementedException();
            public List<Book> GetBooksByBaseId(string baseBookId) => throw new NotImplementedException();
            public (Book Book, bool ExistingCopy) AddWantedEditionCopy(int bookId, int editionId) => throw new NotImplementedException();
            public bool ShouldSearchForMediaType(Book book, string mediaType) => throw new NotImplementedException();
            public List<Book> GetMonitoredBooksForAuthor(int authorId, string mediaType) => throw new NotImplementedException();
            public BookBucketResource GetBookBuckets(string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null) => throw new NotImplementedException();
            public PagedBookResource GetBooksPaged(int offset, int pageSize, string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null) => throw new NotImplementedException();
        }

        private sealed class StubEventAggregator : IEventAggregator
        {
            public List<IEvent> PublishedEvents { get; } = new();

            public void PublishEvent<TEvent>(TEvent @event)
                where TEvent : class, IEvent
            {
                PublishedEvents.Add(@event);
            }
        }

        private sealed class TestableRefreshAuthorService : RefreshAuthorService
        {
            public TestableRefreshAuthorService(IBookService bookService, IEventAggregator eventAggregator, Logger logger)
                : base(MetadataHealthGateStub.Ready(), authorInfo: null,
                    authorService: null,
                    bookService: bookService,
                    editionService: null,
                    metadataProfileService: null,
                    refreshBookService: null,
                    refreshSeriesService: null,
                    eventAggregator: eventAggregator,
                    commandQueueManager: null,
                    mediaFileService: null,
                    historyRepository: global::Chaptarr.Core.Test.Common.ImportLifecycleStubs.NoHistoryRepositoryCalls(),
                    rootFolderService: null,
                    checkIfAuthorShouldBeRefreshed: null,
                    monitorNewBookService: new MonitorNewBookService(logger),
                    configService: null,
                    importListExclusionService: null,
                    syncMetadataService: null,
                    syncQueueService: null,
                    rootFolderSettingsResolver: null,
                    logger: logger, bookRepository: global::Chaptarr.Core.Test.Common.ImportLifecycleStubs.NoBookRepositoryCalls(), authorRepository: global::Chaptarr.Core.Test.Common.ImportLifecycleStubs.NoPendingAuthorSetup())
            {
            }

            public void PublishRefreshComplete(Author author, Author remoteAuthor = null)
            {
                base.PublishRefreshCompleteEvent(author, remoteAuthor);
            }

            public void ProcessAddedBooks(Author author, SortedChildren children)
            {
                base.ProcessChildren(author, children);
            }
        }

        [Test]
        public void refresh_complete_must_publish_the_actual_remote_snapshot_separately_from_the_local_author()
        {
            var events = new StubEventAggregator();
            var service = new TestableRefreshAuthorService(new StubBookService(new List<Book>()), events, LogManager.GetCurrentClassLogger());
            var local = new Author { Id = 10 };
            var remote = new Author { Series = new List<Series> { new Series { GoodreadsSeriesId = "gr:40346" } } };

            service.PublishRefreshComplete(local, remote);

            var published = events.PublishedEvents.OfType<AuthorRefreshCompleteEvent>().Single();
            Assert.That(published.Author, Is.SameAs(local));
            Assert.That(published.RemoteAuthor, Is.SameAs(remote));
        }

        [Test]
        public void refresh_complete_should_not_auto_monitor_visible_unmonitored_books()
        {
            var book = new Book
            {
                Id = 1,
                Title = "Test Book",
                MediaType = BookMediaType.Audiobook,
                AudiobookMonitored = false,
                EbookMonitored = false
            };

            var bookService = new StubBookService(new List<Book> { book });
            var eventAggregator = new StubEventAggregator();
            var service = new TestableRefreshAuthorService(bookService, eventAggregator, LogManager.GetCurrentClassLogger());

            var author = new Author
            {
                Id = 10,
                Name = "Test Author",
                Monitored = true,
                AudiobookMonitorNewItems = NewItemMonitorTypes.New,
                EbookMonitorNewItems = NewItemMonitorTypes.New
            };

            service.PublishRefreshComplete(author);

            Assert.That(book.AudiobookMonitored, Is.False);
            Assert.That(book.EbookMonitored, Is.False);
            Assert.That(bookService.UpdateManyCalls, Is.Empty);
        }

        [Test]
        public void future_release_policy_should_use_the_author_added_date_without_changing_the_author_gate()
        {
            var service = new TestableRefreshAuthorService(
                new StubBookService(new List<Book>()),
                new StubEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var author = new Author
            {
                Name = "Test Author",
                Added = new DateTime(2021, 6, 1),
                AudiobookMonitored = false,
                AudiobookMonitorNewItems = NewItemMonitorTypes.New,
                EbookMonitorNewItems = NewItemMonitorTypes.New
            };
            var added = new Book
            {
                MediaType = BookMediaType.Audiobook,
                ReleaseDate = new DateTime(2021, 6, 2)
            };
            var children = new RefreshEntityServiceBase<Author, Book>.SortedChildren
            {
                Added = new List<Book> { added },
                UpToDate = new List<Book>
                {
                    new Book { MediaType = BookMediaType.Audiobook, ReleaseDate = new DateTime(2099, 1, 1), AudiobookMonitored = false }
                }
            };

            service.ProcessAddedBooks(author, children);

            Assert.That(added.AudiobookMonitored, Is.True);
            Assert.That(author.AudiobookMonitored, Is.False, "The new-row policy must not change the author gate");
        }

        [TestCase("monitored", null, null, false)]
        [TestCase("has files", null, null, false)]
        [TestCase("monitored", "1", null, false)]
        [TestCase("monitored", "1", "2", true)]
        [TestCase("unwanted", null, null, true)]
        [TestCase("other title", null, null, true)]
        [TestCase("other format", null, null, true)]
        public void repeat_listing_of_a_book_already_covered_is_added_unmonitored(string existing, string existingPosition, string addedPosition, bool expected)
        {
            var service = new TestableRefreshAuthorService(
                new StubBookService(new List<Book>()),
                new StubEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var author = new Author { Name = "Test Author", Added = new DateTime(2021, 6, 1), AudiobookMonitorNewItems = NewItemMonitorTypes.New };
            var ebook = existing == "other format";
            var listed = new Book
            {
                Id = 1,
                Title = "Battlefield Korea",
                CleanTitle = existing == "other title" ? "battlefieldtaiwan" : "battlefieldkorea",
                MediaType = ebook ? BookMediaType.Ebook : BookMediaType.Audiobook,
                AudiobookMonitored = existing is "monitored" or "other title",
                EbookMonitored = ebook,
                SeriesPosition = existingPosition,
                BookFiles = existing == "has files" ? new List<BookFile> { new BookFile { Id = 5 } } : new List<BookFile>()
            };
            var added = NewListing(addedPosition);
            var children = new RefreshEntityServiceBase<Author, Book>.SortedChildren
            {
                Added = new List<Book> { added },
                Updated = new List<Book> { listed }
            };

            service.ProcessAddedBooks(author, children);

            Assert.That(added.AudiobookMonitored, Is.EqualTo(expected));
            Assert.That(children.Added, Is.EqualTo(new[] { added }), "the listing itself is still added");
        }

        [Test]
        public void only_the_first_of_two_listings_added_together_is_monitored()
        {
            var service = new TestableRefreshAuthorService(
                new StubBookService(new List<Book>()),
                new StubEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var author = new Author { Name = "Test Author", Added = new DateTime(2021, 6, 1), AudiobookMonitorNewItems = NewItemMonitorTypes.New };
            var children = new RefreshEntityServiceBase<Author, Book>.SortedChildren { Added = new List<Book> { NewListing(null), NewListing(null) } };

            service.ProcessAddedBooks(author, children);

            Assert.That(children.Added.Select(book => book.AudiobookMonitored), Is.EqualTo(new[] { true, false }));
        }

        // The refresh applies the matched remote metadata to the listed book only after new books are processed.
        [TestCase("1", "2", "1", true)]
        [TestCase("2", "1", "1", false)]
        public void repeat_listing_check_uses_the_metadata_this_refresh_applies(string oldPosition, string newPosition, string addedPosition, bool expected)
        {
            var service = new TestableRefreshAuthorService(
                new StubBookService(new List<Book>()),
                new StubEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var author = new Author { Name = "Test Author", Added = new DateTime(2021, 6, 1), AudiobookMonitorNewItems = NewItemMonitorTypes.New };
            var listed = NewListing(oldPosition);
            listed.Id = 1;
            listed.AudiobookMonitored = true;
            var added = NewListing(addedPosition);
            var children = new RefreshEntityServiceBase<Author, Book>.SortedChildren
            {
                Added = new List<Book> { added },
                Updated = new List<Book> { listed },
                Matched = new List<Tuple<Book, Book>> { Tuple.Create(listed, NewListing(newPosition)) }
            };

            service.ProcessAddedBooks(author, children);

            Assert.That(added.AudiobookMonitored, Is.EqualTo(expected));
        }

        private static Book NewListing(string position) => new Book
        {
            Title = "Battlefield Korea",
            CleanTitle = "battlefieldkorea",
            MediaType = BookMediaType.Audiobook,
            ReleaseDate = new DateTime(2021, 6, 2),
            SeriesPosition = position
        };

        [TestCase(NewItemMonitorTypes.All, true)]
        [TestCase(NewItemMonitorTypes.None, false)]
        public void newly_discovered_policy_should_not_depend_on_the_author_gate(NewItemMonitorTypes policy, bool expected)
        {
            var service = new TestableRefreshAuthorService(
                new StubBookService(new List<Book>()),
                new StubEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var author = new Author
            {
                Name = "Test Author",
                AudiobookMonitored = false,
                AudiobookMonitorNewItems = policy
            };
            var added = new Book { MediaType = BookMediaType.Audiobook };
            var children = new RefreshEntityServiceBase<Author, Book>.SortedChildren
            {
                Added = new List<Book> { added }
            };

            service.ProcessAddedBooks(author, children);

            Assert.That(added.AudiobookMonitored, Is.EqualTo(expected));
            Assert.That(author.AudiobookMonitored, Is.False);
        }

        [Test]
        public void initial_refresh_should_defer_book_rows_to_the_one_time_initial_choice()
        {
            var service = new TestableRefreshAuthorService(
                new StubBookService(new List<Book>()),
                new StubEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var author = new Author
            {
                Name = "Initial Import",
                AudiobookMonitored = true,
                AudiobookMonitorNewItems = NewItemMonitorTypes.All,
                AddOptions = new AddAuthorOptions
                {
                    AudiobookMonitor = MonitorTypes.None
                }
            };
            var added = new Book { MediaType = BookMediaType.Audiobook };
            var children = new RefreshEntityServiceBase<Author, Book>.SortedChildren
            {
                Added = new List<Book> { added }
            };

            service.ProcessAddedBooks(author, children);

            Assert.That(added.AudiobookMonitored, Is.False,
                "the initial disk-scan handler owns the one-time book-row choice while AddOptions is present");
        }

        [Test]
        [TestCase(-1, false)]
        [TestCase(0, false)]
        [TestCase(1, true)]
        public void future_release_policy_should_compare_release_date_to_the_author_added_date(int releaseDayOffset, bool expected)
        {
            var service = new MonitorNewBookService(LogManager.GetCurrentClassLogger());
            var author = new Author { Added = new DateTime(2020, 8, 27) };
            var added = new Book { ReleaseDate = author.Added.Date.AddDays(releaseDayOffset) };

            Assert.That(service.ShouldMonitorNewBook(added, author, NewItemMonitorTypes.New), Is.EqualTo(expected));
        }

        [Test]
        public void future_release_policy_should_fail_closed_without_a_release_date_or_author_added_date()
        {
            var service = new MonitorNewBookService(LogManager.GetCurrentClassLogger());

            Assert.Multiple(() =>
            {
                Assert.That(service.ShouldMonitorNewBook(new Book(), new Author { Added = DateTime.UtcNow }, NewItemMonitorTypes.New), Is.False);
                Assert.That(service.ShouldMonitorNewBook(new Book { ReleaseDate = new DateTime(2026, 1, 1) }, new Author(), NewItemMonitorTypes.New), Is.False);
                Assert.That(service.ShouldMonitorNewBook(new Book { ReleaseDate = new DateTime(2026, 1, 1) }, null, NewItemMonitorTypes.New), Is.False);
            });
        }

        [Test]
        public void later_discovery_policy_should_not_rewrite_existing_book_rows()
        {
            var existing = new Book
            {
                MediaType = BookMediaType.Audiobook,
                ReleaseDate = new DateTime(2099, 1, 1),
                AudiobookMonitored = false
            };
            var service = new TestableRefreshAuthorService(
                new StubBookService(new List<Book> { existing }),
                new StubEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var author = new Author
            {
                Added = new DateTime(2020, 1, 1),
                AudiobookMonitorNewItems = NewItemMonitorTypes.All
            };
            var children = new RefreshEntityServiceBase<Author, Book>.SortedChildren
            {
                UpToDate = new List<Book> { existing }
            };

            service.ProcessAddedBooks(author, children);

            Assert.That(existing.AudiobookMonitored, Is.False);
        }
    }
}
