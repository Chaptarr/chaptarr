using System;
using System.Collections.Generic;
using System.Data;
using System.IO.Abstractions;
using System.Linq;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;

namespace Chaptarr.Core.Test.Books
{
    [TestFixture]
    public class BookServiceGetBooksLoadsEditionsFixture
    {
        private sealed class StubBookRepository : IBookRepository
        {
            public List<Book> GetImportListBookIdentities() => All().ToList();

            private readonly Dictionary<int, Book> _booksById;

            public StubBookRepository(IEnumerable<Book> books)
            {
                _booksById = books.ToDictionary(b => b.Id);
            }

            public IEnumerable<Book> Get(IEnumerable<int> ids)
            {
                var distinctIds = ids.Distinct().ToList();
                var books = distinctIds.Where(id => _booksById.ContainsKey(id))
                    .Select(id => _booksById[id])
                    .ToList();

                if (books.Count != distinctIds.Count)
                {
                    throw new ApplicationException("Strict bulk fetch cannot return a partial result");
                }

                return books;
            }

            public Book Get(int id)
            {
                return _booksById.TryGetValue(id, out var book) ? book : null;
            }

            public IEnumerable<Book> FindExisting(IEnumerable<int> ids)
            {
                return ids.Where(id => _booksById.ContainsKey(id))
                    .Select(id => _booksById[id])
                    .ToList();
            }

            public IEnumerable<Book> All() => throw new NotImplementedException();
            public int Count() => throw new NotImplementedException();
            public Book Find(int id) => throw new NotImplementedException();
            public Book Insert(Book model) => throw new NotImplementedException();
            public Book Update(Book model) => throw new NotImplementedException();
            public Book Upsert(Book model) => throw new NotImplementedException();
            public void SetFields(Book model, params System.Linq.Expressions.Expression<Func<Book, object>>[] properties) => throw new NotImplementedException();
            public void Delete(Book model) => throw new NotImplementedException();
            public void Delete(int id) => throw new NotImplementedException();
            public void InsertMany(IList<Book> model) => throw new NotImplementedException();
            public void InsertMany(IList<Book> model, IDbConnection connection, IDbTransaction transaction) => throw new NotImplementedException();
            public void UpdateManyAtomic(IList<Book> books, System.Action<System.Data.IDbConnection, System.Data.IDbTransaction> writeRelated) => throw new System.NotSupportedException();
            public void UpdateMany(IList<Book> model) => throw new NotImplementedException();
            public void SetFields(IList<Book> models, params System.Linq.Expressions.Expression<Func<Book, object>>[] properties) => throw new NotImplementedException();
            public void DeleteMany(List<Book> model) => throw new NotImplementedException();
            public void DeleteManyAtomic(IEnumerable<int> ids, IEnumerable<int> deletedFileIds = null) => throw new NotImplementedException();
            public void DeleteMany(IEnumerable<int> ids) => throw new NotImplementedException();
            public void Purge(bool vacuum = false) => throw new NotImplementedException();
            public bool HasItems() => throw new NotImplementedException();
            public Book Single() => throw new NotImplementedException();
            public Book SingleOrDefault() => throw new NotImplementedException();
            public PagingSpec<Book> GetPaged(PagingSpec<Book> pagingSpec) => throw new NotImplementedException();
            public List<Book> GetBooks(int authorId) => _booksById.Values.Where(book => book.AuthorId == authorId).ToList();
            public List<Book> GetLastBooks(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public List<Book> GetNextBooks(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public List<Book> GetBooksByAuthorId(int authorId) => throw new NotImplementedException();
            public List<Book> GetBooksForRefresh(int authorId, IEnumerable<string> providerIds) => throw new NotImplementedException();
            public List<Book> GetBooksByFileIds(IEnumerable<int> fileIds) => throw new NotImplementedException();
            public Book FindByTitle(int authorId, string title) => throw new NotImplementedException();
            public Book FindByIsbn(string isbn) => throw new NotImplementedException();
            public Book FindByAsin(string asin) => throw new NotImplementedException();
            public Book FindByProviderIds(string hardcoverBookId = null, string goodreadsBookId = null, string openLibraryWorkId = null) => throw new NotImplementedException();
            public Book FindByProviderIdAndMediaType(string provider, string providerId, BookMediaType mediaType) => throw new NotImplementedException();
            public List<Book> FindAllByProviderIdAndMediaType(string provider, string providerId, BookMediaType mediaType) => new List<Book>();
            public List<Book> FindTitleSlugConflicts(IEnumerable<string> slugs, IDbConnection connection = null, IDbTransaction transaction = null) => new List<Book>();
            public List<Book> FindBySlug(string titleSlug) => throw new NotImplementedException();
            public PagingSpec<Book> BooksWithoutFiles(PagingSpec<Book> pagingSpec) => throw new NotImplementedException();
            public PagingSpec<Book> BooksWhereCutoffUnmet(PagingSpec<Book> pagingSpec, List<QualitiesBelowCutoff> qualitiesBelowCutoff) => throw new NotImplementedException();
            public List<Book> BooksBetweenDates(DateTime startDate, DateTime endDate, bool includeUnmonitored) => throw new NotImplementedException();
            public List<Book> AuthorBooksBetweenDates(Author author, DateTime startDate, DateTime endDate, bool includeUnmonitored) => throw new NotImplementedException();
            public void SetMonitored(IEnumerable<int> ids, bool monitored) => throw new NotImplementedException();
            public List<Book> GetAuthorBooksWithFiles(Author author) => throw new NotImplementedException();
            public List<Book> GetBooksBySeries(int seriesId) => throw new NotImplementedException();
            public List<Book> GetMonitoredBooksForAuthor(int authorId, string mediaType) => throw new NotImplementedException();
            public void SetMonitoringForAuthorBooks(int authorId, string mediaType, bool monitored) => throw new NotImplementedException();
            public void UpdateMonitoringByAuthorAndMediaType(int authorId, BookMediaType mediaType, bool monitored, IEnumerable<int> exceptBookIds = null) => throw new NotImplementedException();
            public BookBucketResource GetBookBuckets(string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null) => throw new NotImplementedException();
            public PagedBookResource GetBooksPaged(int offset, int pageSize, string sortKey, string sortDirection, bool includeUnmonitored = false, string mediaType = null, bool? downloaded = null) => throw new NotImplementedException();

            public List<Book> GetBooksByAuthorIds(IEnumerable<int> authorIds, BookMediaType mediaType)
            {
                var authorIdSet = authorIds.ToHashSet();
                return _booksById.Values.Where(b => authorIdSet.Contains(b.AuthorId) && b.MediaType == mediaType).ToList();
            }

            public List<AuthorBookCount> GetBookCountsByAuthor(BookMediaType mediaType)
            {
                return _booksById.Values
                    .Where(b => b.MediaType == mediaType)
                    .GroupBy(b => b.AuthorId)
                    .Select(g => new AuthorBookCount { AuthorId = g.Key, BookCount = g.Count() })
                    .ToList();
            }
        }

        private sealed class StubEditionService : IEditionService
        {
            private readonly List<Edition> _editions;

            public StubEditionService(IEnumerable<Edition> editions)
            {
                _editions = editions.ToList();
            }

            public List<Edition> GetEditionsByBook(IEnumerable<int> bookIds)
            {
                var idSet = bookIds?.ToHashSet() ?? new HashSet<int>();
                return _editions.Where(e => idSet.Contains(e.BookId)).ToList();
            }

            public Edition GetEdition(int id) => throw new NotImplementedException();
            public List<Edition> GetEditions(IEnumerable<int> ids) => throw new NotImplementedException();
            public Edition GetEditionByForeignEditionId(string foreignEditionId) => throw new NotImplementedException();
            public Edition GetEditionByHardcoverEditionId(string hardcoverEditionId) => throw new NotImplementedException();
            public Edition GetEditionByGoodreadsEditionId(long goodreadsEditionId) => throw new NotImplementedException();
            public Edition GetEditionByGoogleBooksEditionId(string googleBooksEditionId) => throw new NotImplementedException();
            public Edition GetEditionByOpenLibraryEditionId(string openLibraryEditionId) => throw new NotImplementedException();
            public Edition GetEditionByProviderAndId(string providerPrefix, string providerId) => throw new NotImplementedException();
            public System.Collections.Generic.List<Edition> GetEditionsByProviderAndId(string providerPrefix, string providerId) => new System.Collections.Generic.List<Edition>();
            public List<Edition> GetMonitoredEditionsForBookList(IReadOnlyCollection<int> bookIds) => throw new NotImplementedException();
            public void InsertMany(List<Edition> editions) => throw new NotImplementedException();
            public void InsertMany(List<Edition> editions, IDbConnection connection, IDbTransaction transaction) => throw new NotImplementedException();
            public void UpdateMany(List<Edition> editions, System.Data.IDbConnection connection, System.Data.IDbTransaction transaction, Edition selectedEdition = null) => throw new System.NotSupportedException();
            public void UpdateMany(List<Edition> editions) => throw new NotImplementedException();
            public void DeleteMany(List<Edition> editions) => throw new NotImplementedException();
            public List<Edition> GetEditionsForRefresh(int bookId) => throw new NotImplementedException();
            public List<Edition> GetEditionsByBook(int bookId) => _editions.Where(e => e.BookId == bookId).ToList();
            public List<Edition> GetEditionsByAuthor(int authorId, bool onlyMonitored = false) => _editions.Where(edition => !onlyMonitored || edition.Monitored).ToList();
            public Edition FindByTitle(int authorId, string title) => throw new NotImplementedException();
            public Edition FindByTitleInexact(int authorId, string title) => throw new NotImplementedException();
            public List<Edition> GetCandidates(int authorId, string title) => throw new NotImplementedException();
            public List<Edition> SetMonitored(Edition edition, bool isManualSelection = false) => throw new NotImplementedException();

            public void RefreshProviderAliases(List<Edition> editions) { }
            public void UpdateSelection(List<Edition> editions) => UpdateMany(editions);
        }

        private sealed class StubRootFolderService : IRootFolderService
        {
            private readonly List<RootFolder> _rootFolders;

            public StubRootFolderService(params RootFolder[] rootFolders)
            {
                _rootFolders = rootFolders.ToList();
            }

            public List<RootFolder> All() => _rootFolders;
            public List<RootFolder> AllWithSpaceStats() => throw new NotImplementedException();
            public RootFolder Add(RootFolder rootFolder) => throw new NotImplementedException();
            public RootFolder Update(RootFolder rootFolder) => throw new NotImplementedException();
            public void Remove(int id) => throw new NotImplementedException();
            public RootFolder Get(int id) => throw new NotImplementedException();
            public List<RootFolder> AllForTag(int tagId) => throw new NotImplementedException();
            public RootFolder GetBestRootFolder(string path) => throw new NotImplementedException();
            public RootFolder GetBestRootFolder(string path, List<RootFolder> allRootFolders) => throw new NotImplementedException();
            public string GetBestRootFolderPath(string path) => throw new NotImplementedException();
            public string GetBestRootFolderPath(string path, List<RootFolder> allRootFolders) => throw new NotImplementedException();
        }

        private sealed class StubAuthorService : IAuthorService
        {
            private readonly Dictionary<int, Author> _authors;

            public StubAuthorService(IEnumerable<Author> authors)
            {
                _authors = authors.ToDictionary(a => a.Id);
            }

            public Author GetAuthor(int authorId)
            {
                return _authors.TryGetValue(authorId, out var author) ? author : null;
            }

            public List<Author> GetExistingAuthors(IEnumerable<int> authorIds) => authorIds?.Distinct().Where(_authors.ContainsKey).Select(id => _authors[id]).ToList() ?? new List<Author>();

            public List<Author> GetAuthors(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public Author AddAuthor(Author newAuthor, bool doRefresh) => throw new NotImplementedException();
            public List<Author> AddAuthors(List<Author> newAuthors, bool doRefresh) => throw new NotImplementedException();
            public Author FindByProviderId(string provider, string providerId) => throw new NotImplementedException();
            public Author FindByName(string title) => throw new NotImplementedException();
            public List<Author> GetCandidates(string title) => throw new NotImplementedException();
            public List<Author> GetReportCandidates(string reportTitle) => throw new NotImplementedException();
            public void DeleteAuthor(int authorId, bool deleteFiles, bool addImportListExclusion = false) => throw new NotImplementedException();
            public void DeleteAuthors(List<int> authorIds, bool deleteFiles, bool addImportListExclusion = false, BookMediaType? mediaType = null, bool applyToBothFormats = false, bool deleteOtherAuthorsFiles = false) => throw new NotImplementedException();
            public List<Author> GetAllAuthors(bool bypassCache = false) => throw new NotImplementedException();
            public Dictionary<int, List<int>> GetAllAuthorTags() => throw new NotImplementedException();
            public List<Author> AllForTag(int tagId) => throw new NotImplementedException();
            public Author UpdateAuthor(Author author, System.Action<System.Data.IDbConnection, System.Data.IDbTransaction> beforeSave) => throw new System.NotSupportedException();
            public Author UpdateAuthor(Author author) => throw new NotImplementedException();
            public Author UpdateAuthorProgressiveSettings(Author author, int? audiobookQualityProfileId, int? audiobookMetadataProfileId, int? audiobookMonitorExisting, bool? audiobookMonitorFuture, int? ebookQualityProfileId, int? ebookMetadataProfileId, int? ebookMonitorExisting, bool? ebookMonitorFuture, string rootFolderPath) => throw new NotImplementedException();
            public List<Author> UpdateAuthors(List<Author> authors, bool useExistingRelativeFolder) => throw new NotImplementedException();
            public List<KeyValuePair<int, string>> AllAuthorPaths() => throw new NotImplementedException();
            public bool AuthorPathExists(string folder) => throw new NotImplementedException();
            public void SetAddOptions(Author author) => throw new NotImplementedException();
            public void SetMediaTypeMonitoring(int authorId, string mediaType, bool monitored) => throw new NotImplementedException();
            public long GetAuthorSizeForMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public void UpdateLastSelectedMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public List<Book> GetAuthorBooksFromCache(int authorId) => throw new NotImplementedException();
            public List<int> GetAuthorIdsByMetadataProfileId(int metadataProfileId) => new List<int>();
            public void ClearAuthorCache() => throw new NotImplementedException();
        }

        private sealed class StubSeriesBookLinkRepository : ISeriesBookLinkRepository
        {
            public List<SeriesBookLink> GetLinksByBook(List<int> bookIds) => new();
            public HashSet<int> GetClaimedBookIdsForSeriesIdentity(BookMediaType mediaType, string goodreadsSeriesId) => new();

            public IEnumerable<SeriesBookLink> All() => throw new NotImplementedException();
            public int Count() => throw new NotImplementedException();
            public SeriesBookLink Find(int id) => throw new NotImplementedException();
            public SeriesBookLink Get(int id) => throw new NotImplementedException();
            public IEnumerable<SeriesBookLink> Get(IEnumerable<int> ids) => throw new NotImplementedException();
            public SeriesBookLink Insert(SeriesBookLink model) => throw new NotImplementedException();
            public SeriesBookLink Update(SeriesBookLink model) => throw new NotImplementedException();
            public SeriesBookLink Upsert(SeriesBookLink model) => throw new NotImplementedException();
            public void SetFields(SeriesBookLink model, params System.Linq.Expressions.Expression<Func<SeriesBookLink, object>>[] properties) => throw new NotImplementedException();
            public void Delete(SeriesBookLink model) => throw new NotImplementedException();
            public void Delete(int id) => throw new NotImplementedException();
            public void InsertMany(IList<SeriesBookLink> model) => throw new NotImplementedException();
            public void InsertMany(IList<SeriesBookLink> model, IDbConnection connection, IDbTransaction transaction) => throw new NotImplementedException();
            public void UpdateMany(IList<SeriesBookLink> model) => throw new NotImplementedException();
            public void SetFields(IList<SeriesBookLink> models, params System.Linq.Expressions.Expression<Func<SeriesBookLink, object>>[] properties) => throw new NotImplementedException();
            public void DeleteMany(List<SeriesBookLink> model) => throw new NotImplementedException();
            public void DeleteMany(IEnumerable<int> ids) => throw new NotImplementedException();
            public void Purge(bool vacuum = false) => throw new NotImplementedException();
            public bool HasItems() => throw new NotImplementedException();
            public SeriesBookLink Single() => throw new NotImplementedException();
            public SeriesBookLink SingleOrDefault() => throw new NotImplementedException();
            public PagingSpec<SeriesBookLink> GetPaged(PagingSpec<SeriesBookLink> pagingSpec) => throw new NotImplementedException();

            public List<SeriesBookLink> GetLinksBySeries(int seriesId) => throw new NotImplementedException();
            public List<SeriesBookLink> GetLinksBySeriesAndAuthor(int seriesId, string foreignAuthorId) => throw new NotImplementedException();
        }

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

            private readonly List<BookFile> _files;

            public StubMediaFileService(IEnumerable<BookFile> files)
            {
                _files = files.ToList();
            }

            public List<BookFile> GetFilesByBooks(List<int> bookIds)
            {
                return _files.ToList();
            }

            public List<BookFile> GetFilesByEdition(int editionId)
            {
                throw new AssertionException("GetBook should batch-load files with GetFilesByBooks");
            }

            public BookFile Add(BookFile bookFile) => throw new NotImplementedException();
            public void AddMany(List<BookFile> bookFiles) => throw new NotImplementedException();
            public void Update(BookFile bookFile) => throw new NotImplementedException();
            public (int Relinked, int Reclassified) RelinkAndClassifyFilesByBook(int bookId, int? editionId, NzbDrone.Core.Books.BookMediaType mediaType, NzbDrone.Core.MediaFiles.AudioProductionCorrection correction, System.Data.IDbConnection connection, System.Data.IDbTransaction transaction) => throw new System.NotSupportedException();

            public void Update(List<BookFile> bookFiles) => throw new NotImplementedException();
            public void Delete(BookFile bookFile, DeleteMediaFileReason reason) => throw new NotImplementedException();
            public void DeleteMany(List<BookFile> bookFiles, DeleteMediaFileReason reason) => throw new NotImplementedException();
            public List<IFileInfo> FilterUnchangedFiles(List<IFileInfo> files, FilterFilesType filter) => throw new NotImplementedException();
            public List<BookFile> GetFilesByAuthor(int authorId) => throw new NotImplementedException();
            public List<BookFile> GetFilesByBook(int bookId) => throw new NotImplementedException();
            public List<BookFile> GetUnmappedFiles() => throw new NotImplementedException();
            public BookFile Get(int id) => throw new NotImplementedException();
            public List<BookFile> Get(IEnumerable<int> ids) => throw new NotImplementedException();
            public List<BookFile> GetFilesWithBasePath(string path) => throw new NotImplementedException();
            public List<BookFile> GetFilesWithBasePath(string path, string mediaType) => throw new NotImplementedException();
            public List<BookFile> GetFileWithPath(List<string> path) => throw new NotImplementedException();
            public BookFile GetFileWithPath(string path) => throw new NotImplementedException();
            public void UpdateMediaInfo(List<BookFile> bookFiles) => throw new NotImplementedException();
            public List<BookFile> GetFilesByAuthorAndMediaType(int authorId, string mediaType) => throw new NotImplementedException();
        }

        [Test]
        public void search_catalog_should_load_only_displayed_editions_without_lazy_fallback()
        {
            var author = new Author { Id = 10, Name = "Frank Herbert" };
            var books = new[]
            {
                new Book { Id = 1, AuthorId = author.Id, Title = "Dune", AnyEditionOk = true },
                new Book { Id = 2, AuthorId = author.Id, Title = "Dune Messiah", AudiobookMonitored = false },
                new Book { Id = 3, AuthorId = author.Id, Title = "Children of Dune" }
            };
            var editions = new[]
            {
                new Edition { Id = 1, BookId = 1, Title = "Dune", Monitored = true },
                new Edition { Id = 2, BookId = 1, Title = "Der Wüstenplanet", Monitored = false },
                new Edition { Id = 3, BookId = 2, Title = "Dune Messiah", Monitored = true }
            };
            var service = new BookService(new StubBookRepository(books), new StubEditionService(editions),
                eventAggregator: null, new StubAuthorService(new[] { author }), mediaFileService: null,
                rootFolderService: null, new StubSeriesBookLinkRepository(), multiCopySeriesService: null, logger: LogManager.GetCurrentClassLogger());
            var catalog = service.GetBooksByAuthor(author.Id, onlyMonitoredEditions: true);

            Assert.That(catalog.SelectMany(book => book.Editions).Select(edition => edition.Title), Is.EquivalentTo(new[] { "Dune", "Dune Messiah" }));
            Assert.That(catalog.Single(book => book.Id == 3).Editions, Is.Empty);
        }

        [Test]
        public void should_load_editions_when_getting_books()
        {
            var book = new Book { Id = 1, Title = "Norby and Yobo's Great Adventure & Norby and the Oldest Dragon" };
            book.AuthorId = 10;

            var author = new Author { Id = 10, Name = "Isaac Asimov" };
            var edition = new Edition { Id = 100, BookId = 1, Title = "Norby and Yobo's Great Adventure & Norby and the Oldest Dragon (Book 8)", Monitored = true };

            var repo = new StubBookRepository(new[] { book });
            var editionService = new StubEditionService(new[] { edition });
            var authorService = new StubAuthorService(new[] { author });
            var seriesBookLinkRepository = new StubSeriesBookLinkRepository();

            var service = new BookService(repo,
                editionService,
                eventAggregator: null,
                authorService,
                mediaFileService: null,
                rootFolderService: null,
                seriesBookLinkRepository,
                multiCopySeriesService: null,
                logger: LogManager.GetCurrentClassLogger());

            var results = service.GetBooks(new[] { 1 });

            Assert.That(results, Has.Count.EqualTo(1));
            Assert.That(results[0].Editions, Is.Not.Null);
            Assert.That(results[0].Editions, Has.Count.EqualTo(1));
            Assert.That(results[0].Editions[0].Id, Is.EqualTo(100));
        }

        [Test]
        public void should_preserve_requested_order_and_skip_missing_ids_when_getting_existing_books()
        {
            var author = new Author { Id = 10, Name = "Isaac Asimov" };
            var books = new[]
            {
                new Book { Id = 2, AuthorId = 10, Title = "Book Two" },
                new Book { Id = 5, AuthorId = 10, Title = "Book Five" }
            };
            var editions = new[]
            {
                new Edition { Id = 200, BookId = 2, Title = "Book Two", Monitored = true },
                new Edition { Id = 500, BookId = 5, Title = "Book Five", Monitored = true }
            };

            var service = new BookService(
                new StubBookRepository(books),
                new StubEditionService(editions),
                eventAggregator: null,
                authorService: new StubAuthorService(new[] { author }),
                mediaFileService: null,
                rootFolderService: null,
                new StubSeriesBookLinkRepository(),
                multiCopySeriesService: null,
                logger: LogManager.GetCurrentClassLogger());

            var results = service.GetExistingBooks(new[] { 5, 2, 99, 2, 0 });

            Assert.That(results.Select(book => book.Id), Is.EqualTo(new[] { 5, 2 }));
        }

        [Test]
        public void should_batch_load_files_for_book_in_edition_iteration_order()
        {
            var author = new Author { Id = 10, Name = "Isaac Asimov" };
            var book = new Book { Id = 1, AuthorId = 10, Title = "Foundation" };
            var editions = new[]
            {
                new Edition { Id = 20, BookId = 1, Title = "Second Edition", Monitored = true },
                new Edition { Id = 10, BookId = 1, Title = "First Edition", Monitored = true },
                new Edition { Id = 30, BookId = 1, Title = "Fileless Edition", Monitored = true }
            };
            var files = new[]
            {
                new BookFile { Id = 300, EditionId = 10 },
                new BookFile { Id = 200, EditionId = 20 },
                new BookFile { Id = 100, EditionId = 20 }
            };

            var service = new BookService(
                new StubBookRepository(new[] { book }),
                new StubEditionService(editions),
                eventAggregator: null,
                authorService: new StubAuthorService(new[] { author }),
                mediaFileService: new StubMediaFileService(files),
                rootFolderService: null,
                new StubSeriesBookLinkRepository(),
                multiCopySeriesService: null,
                logger: LogManager.GetCurrentClassLogger());

            var result = service.GetBook(1);

            Assert.That(result.BookFiles.Select(file => file.Id), Is.EqualTo(new[] { 100, 200, 300 }));
            Assert.That(result.Editions[0].BookFiles.Select(file => file.Id), Is.EqualTo(new[] { 100, 200 }));
            Assert.That(result.Editions[1].BookFiles.Select(file => file.Id), Is.EqualTo(new[] { 300 }));
            Assert.That(result.Editions[2].BookFiles, Is.Null);
        }

        [TestCase(BookMediaType.Audiobook, 1, 10)]
        [TestCase(BookMediaType.Ebook, 2, 20)]
        public void bookshelf_books_should_carry_only_monitored_editions_of_the_requested_media_type(BookMediaType mediaType, int expectedBookId, int expectedEditionId)
        {
            var service = CreateBookshelfService(new RootFolder { FolderType = FolderType.Mixed });

            var results = service.GetBooksForBookshelf(new[] { 10, 99 }, mediaType);

            Assert.That(results.Select(book => book.Id), Is.EqualTo(new[] { expectedBookId }));
            Assert.That(results[0].Editions.Select(edition => edition.Id), Is.EqualTo(new[] { expectedEditionId }));
            Assert.That(results[0].BookFiles, Is.Empty);
        }

        [TestCase(BookMediaType.Audiobook, FolderType.Ebook)]
        [TestCase(BookMediaType.Ebook, FolderType.Audiobook)]
        public void bookshelf_should_be_empty_without_a_root_folder_for_the_media_type(BookMediaType mediaType, FolderType otherFolderType)
        {
            var service = CreateBookshelfService(new RootFolder { FolderType = otherFolderType });

            Assert.That(service.GetBookshelfAuthorCounts(mediaType), Is.Empty);
            Assert.That(service.GetBooksForBookshelf(new[] { 10 }, mediaType), Is.Empty);
        }

        [Test]
        public void bookshelf_author_counts_should_be_scoped_to_the_media_type()
        {
            var service = CreateBookshelfService(new RootFolder { FolderType = FolderType.Mixed });

            var counts = service.GetBookshelfAuthorCounts(BookMediaType.Ebook);

            Assert.That(counts.Select(count => (count.AuthorId, count.BookCount)), Is.EqualTo(new[] { (10, 1) }));
        }

        private static BookService CreateBookshelfService(params RootFolder[] rootFolders)
        {
            var author = new Author { Id = 10, Name = "Isaac Asimov" };
            var books = new[]
            {
                new Book { Id = 1, AuthorId = 10, Title = "Foundation", MediaType = BookMediaType.Audiobook },
                new Book { Id = 2, AuthorId = 10, Title = "Foundation", MediaType = BookMediaType.Ebook }
            };
            var editions = new[]
            {
                new Edition { Id = 10, BookId = 1, Title = "Foundation", Monitored = true },
                new Edition { Id = 11, BookId = 1, Title = "Foundation", Monitored = false },
                new Edition { Id = 20, BookId = 2, Title = "Foundation", Monitored = true }
            };

            return new BookService(
                new StubBookRepository(books),
                new StubEditionService(editions),
                eventAggregator: null,
                authorService: new StubAuthorService(new[] { author }),
                mediaFileService: null,
                rootFolderService: new StubRootFolderService(rootFolders),
                new StubSeriesBookLinkRepository(),
                multiCopySeriesService: null,
                logger: LogManager.GetCurrentClassLogger());
        }
    }
}
