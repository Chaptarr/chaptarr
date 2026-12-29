using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using NzbDrone.Core.Profiles.Metadata;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Books;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.IndexerSearch
{
    public interface ISearchForReleases
    {
        Task<List<DownloadDecision>> BookSearch(int bookId, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false);
        Task<List<DownloadDecision>> BookSearch(Book book, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false);
        Task<List<DownloadDecision>> BookSearch(Book book, List<Book> authorCatalog, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false);
        Task<BookSearchResult> BookSearchWithOutcome(Book book, List<Book> authorCatalog, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false);
        Task<List<DownloadDecision>> AuthorSearch(int authorId, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, BookMediaType? mediaType, CancellationToken cancellationToken);
        Task AuthorSearch(int authorId, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, BookMediaType? mediaType, Func<IReadOnlyList<Book>, Task> onSearchStarted, Func<Book, BookSearchResult, Exception, Task> onBookCompleted, CancellationToken cancellationToken = default);
    }

    public class ReleaseSearchService : ISearchForReleases
    {
        private readonly IIndexerFactory _indexerFactory;
        private readonly IEditionService _editions;
        private readonly IMetadataProfileService _profiles;
        private readonly IBookService _bookService;
        private readonly IAuthorService _authorService;
        private readonly IMakeDownloadDecision _makeDownloadDecision;
        private readonly Logger _logger;

        public ReleaseSearchService(IIndexerFactory indexerFactory,
                                IBookService bookService,
                                IAuthorService authorService,
                                IEditionSelector editionSelector,
                                IMakeDownloadDecision makeDownloadDecision,
                                Logger logger,
                                IEditionService editions = null,
                                IMetadataProfileService profiles = null)
        {
            _editions = editions;
            _profiles = profiles;
            _indexerFactory = indexerFactory;
            _bookService = bookService;
            _authorService = authorService;
            _makeDownloadDecision = makeDownloadDecision;
            _logger = logger;
        }

        public async Task<List<DownloadDecision>> BookSearch(int bookId, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false)
        {
            var book = _bookService.GetBook(bookId);
            return await BookSearch(book, missingOnly, userInvokedSearch, interactiveSearch, allowUnmonitored);
        }

        public async Task<List<DownloadDecision>> AuthorSearch(int authorId, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, BookMediaType? mediaType, CancellationToken cancellationToken)
        {
            var downloadDecisions = new List<DownloadDecision>();

            await AuthorSearch(authorId, missingOnly, userInvokedSearch, interactiveSearch, mediaType,
                null,
                (_, decisions, _) =>
                {
                    downloadDecisions.AddRange(decisions.Decisions);
                    return Task.CompletedTask;
                },
                cancellationToken);

            return DeDupeDecisions(downloadDecisions);
        }

        public async Task AuthorSearch(int authorId, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, BookMediaType? mediaType, Func<IReadOnlyList<Book>, Task> onSearchStarted, Func<Book, BookSearchResult, Exception, Task> onBookCompleted, CancellationToken cancellationToken = default)
        {
            var author = _authorService.GetAuthor(authorId);
            await AuthorSearch(author, missingOnly, userInvokedSearch, interactiveSearch, mediaType, onSearchStarted, onBookCompleted, cancellationToken);
        }

        public async Task AuthorSearch(Author author, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, BookMediaType? mediaType = null, Func<IReadOnlyList<Book>, Task> onSearchStarted = null, Func<Book, BookSearchResult, Exception, Task> onBookCompleted = null, CancellationToken cancellationToken = default)
        {
            var authorCatalog = GetAuthorCatalog(author, null);
            var books = authorCatalog
                .Where(book => (!mediaType.HasValue || book.MediaType == mediaType.Value) && book.IsMonitoredWithAuthor())
                .ToList();
            books = FilterBooksByConfiguredMediaProfiles(author, books);
            var orderedBooks = books.OrderBy(book => book.LastSearchTime ?? DateTime.MinValue).ToList();

            if (onSearchStarted != null)
            {
                await onSearchStarted(orderedBooks.AsReadOnly());
            }

            if (orderedBooks.Count == 0)
            {
                _logger.Debug("[RELEASE_SEARCH_SERVICE] Skipping author search for '{0}' because no monitored books have a configured quality profile for their media type", author?.Name ?? "NULL");
                return;
            }

            foreach (var book in orderedBooks)
            {
                cancellationToken.ThrowIfCancellationRequested();

                BookSearchResult bookDecisions = new();
                Exception searchException = null;
                try
                {
                    bookDecisions = await BookSearchWithOutcome(book, authorCatalog, missingOnly, userInvokedSearch, interactiveSearch);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Unable to search for book: [{0}]", book);
                    searchException = ex;
                }

                if (onBookCompleted != null)
                {
                    try
                    {
                        await onBookCompleted(book, bookDecisions, searchException);
                    }
                    catch (Exception callbackException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        _logger.Error(callbackException, "Unable to publish search results for book: [{0}]", book);

                        try
                        {
                            await onBookCompleted(book, new BookSearchResult(), callbackException);
                        }
                        catch (Exception errorCallbackException)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            _logger.Error(errorCallbackException, "Unable to publish the failed search result for book: [{0}]", book);
                            throw;
                        }
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        public Task<List<DownloadDecision>> BookSearch(Book book, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false)
        {
            return BookSearch(book, null, missingOnly, userInvokedSearch, interactiveSearch, allowUnmonitored);
        }

        public async Task<List<DownloadDecision>> BookSearch(Book book, List<Book> authorCatalog, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false)
        {
            return (await BookSearchWithOutcome(book, authorCatalog, missingOnly, userInvokedSearch, interactiveSearch, allowUnmonitored)).Decisions;
        }

        public async Task<BookSearchResult> BookSearchWithOutcome(Book book, List<Book> authorCatalog, bool missingOnly, bool userInvokedSearch, bool interactiveSearch, bool allowUnmonitored = false)
        {
            _logger.Debug("[RELEASE_SEARCH_SERVICE] ===== BookSearch STARTED =====");
            _logger.Debug("[RELEASE_SEARCH_SERVICE] Book: '{0}' (ID: {1}, AuthorId: {2}, MediaType: {3})", book?.Title ?? "NULL", book?.Id ?? -1, book?.AuthorId ?? -1, book?.MediaType);
            _logger.Debug("[RELEASE_SEARCH_SERVICE] Parameters: missingOnly={0}, userInvokedSearch={1}, interactiveSearch={2}", missingOnly, userInvokedSearch, interactiveSearch);

            var author = (interactiveSearch || allowUnmonitored) && book.Author?.Id == book.AuthorId ? book.Author : null;
            if (author == null)
            {
                _logger.Debug("[RELEASE_SEARCH_SERVICE] Getting author with ID {0}...", book.AuthorId);
                author = _authorService.GetAuthor(book.AuthorId);
            }

            book.Author = author;

            if (!interactiveSearch && !allowUnmonitored && !book.IsMonitoredWithAuthor())
            {
                _logger.Debug("[RELEASE_SEARCH_SERVICE] Skipping book search for '{0}' because the book or its author {1} side is not monitored",
                    book?.Title ?? "NULL",
                    book?.MediaType == BookMediaType.Ebook ? "ebook" : "audiobook");
                return new BookSearchResult();
            }

            _logger.Debug("[RELEASE_SEARCH_SERVICE] Retrieved author: '{0}' (ID: {1})", author?.Name ?? "NULL", author?.Id ?? -1);
            _logger.Debug("[RELEASE_SEARCH_SERVICE] Author profile IDs - AudiobookQualityProfileId: {0}, EbookQualityProfileId: {1}", author?.AudiobookQualityProfileId ?? -999, author?.EbookQualityProfileId ?? -999);
            _logger.Debug("[RELEASE_SEARCH_SERVICE] Author profile objects - AudiobookQualityProfile: {0}, EbookQualityProfile: {1}",
                author?.AudiobookQualityProfileId.HasValue == true ? $"LOADED ('{author.AudiobookQualityProfile?.Value?.Name ?? "Unknown"}')" : "NULL",
                author?.EbookQualityProfileId.HasValue == true ? $"LOADED ('{author.EbookQualityProfile?.Value?.Name ?? "Unknown"}')" : "NULL");

            if (!HasConfiguredQualityProfileForMediaType(author, book?.MediaType ?? BookMediaType.Audiobook))
            {
                _logger.Debug("[RELEASE_SEARCH_SERVICE] Skipping book search for '{0}' because author '{1}' has no configured quality profile for media type {2}",
                    book?.Title ?? "NULL",
                    author?.Name ?? "NULL",
                    book?.MediaType ?? BookMediaType.Audiobook);
                return new BookSearchResult();
            }

            _logger.Debug("[RELEASE_SEARCH_SERVICE] Creating search criteria...");
            if (book.MediaType == BookMediaType.Ebook && author.EbookMetadataProfileId is > 0 && _editions != null)
            {
                var languages = _profiles?.Get(author.EbookMetadataProfileId.Value)?.SearchLanguages;
                if (!string.IsNullOrWhiteSpace(languages))
                {
                    book = book.WithSearchTitles(TranslatedTitles(languages, _editions.GetEditionsByBook(book.Id)));
                }
            }

            var searchSpec = CreateBookSearchCriteria(author, book, authorCatalog, userInvokedSearch, interactiveSearch, !allowUnmonitored);

            var queries = new List<BookSearchCriteria> { searchSpec };
            foreach (var title in book.SearchTitles)
            {
                var query = CreateBookSearchCriteria(author, book, searchSpec.AuthorCatalog, userInvokedSearch, interactiveSearch, !allowUnmonitored);
                query.BookTitle = title;
                if (!queries.Any(q => string.Equals(q.BookQuery, query.BookQuery, StringComparison.OrdinalIgnoreCase)))
                {
                    queries.Add(query);
                }
            }

            async Task<IList<ReleaseInfo>> Fetch(IIndexer indexer)
            {
                if (queries.Count == 1)
                {
                    return await indexer.Fetch(searchSpec);
                }

                var reports = new List<ReleaseInfo>();
                foreach (var query in queries)
                {
                    reports.AddRange(await DispatchIndexer(i => i.Fetch(query), indexer, searchSpec));
                }

                return reports;
            }

            return new BookSearchResult
            {
                Decisions = await Dispatch(Fetch, searchSpec),
                Indexers = searchSpec.IndexerStatistics
            };
        }

        internal static string[] TranslatedTitles(string languages, IEnumerable<Edition> editions)
        {
            var requested = languages.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return editions.Where(e => e.IsEbook && !string.IsNullOrWhiteSpace(e.Title) && requested.Contains(e.Language))
                .OrderByDescending(e => e.Monitored).ThenBy(e => e.Id)
                .DistinctBy(e => e.Language, StringComparer.OrdinalIgnoreCase)
                .Select(e => e.Title.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        internal BookSearchCriteria CreateBookSearchCriteria(Author author, Book book, List<Book> authorCatalog,
                                                             bool userInvokedSearch, bool interactiveSearch, bool monitoredBooksOnly = true)
        {
            var searchSpec = Get<BookSearchCriteria>(author, new List<Book> { book }, authorCatalog, userInvokedSearch, interactiveSearch, monitoredBooksOnly);

            // Search the same edition the API/UI displays: the single monitored edition.
            var selectedEdition = book.Editions?
                .Where(e => e != null && e.Monitored)
                .OrderBy(e => e.Id)
                .FirstOrDefault();

            searchSpec.BookTitle = GetSearchBookTitle(book, selectedEdition) ?? string.Empty;

            // searchSpec.BookIsbn = book.Isbn13;
            if (book.ReleaseDate.HasValue)
            {
                searchSpec.BookYear = book.ReleaseDate.Value.Year;
            }

            return searchSpec;
        }

        internal static string GetSearchBookTitle(Book book, Edition selectedEdition)
        {
            if (book == null)
            {
                return string.Empty;
            }

            // Keep searches honest: use the monitored edition title (the one displayed in the UI),
            // falling back to the book title if needed.
            var selectedTitle = selectedEdition?.Title;
            if (!string.IsNullOrWhiteSpace(selectedTitle))
            {
                return selectedTitle;
            }

            return book.Title ?? string.Empty;
        }

        internal static bool HasConfiguredQualityProfileForMediaType(Author author, BookMediaType mediaType)
        {
            if (author == null)
            {
                return false;
            }

            return mediaType switch
            {
                BookMediaType.Ebook => author.EbookQualityProfileId.HasValue && author.EbookQualityProfileId.Value > 0,
                _ => author.AudiobookQualityProfileId.HasValue && author.AudiobookQualityProfileId.Value > 0,
            };
        }

        internal static List<Book> FilterBooksByConfiguredMediaProfiles(Author author, IEnumerable<Book> books)
        {
            return (books ?? Enumerable.Empty<Book>())
                .Where(book => book != null && HasConfiguredQualityProfileForMediaType(author, book.MediaType))
                .ToList();
        }

        private TSpec Get<TSpec>(Author author, List<Book> books, List<Book> authorCatalog, bool userInvokedSearch, bool interactiveSearch, bool monitoredBooksOnly = true)
            where TSpec : SearchCriteriaBase, new()
        {
            _logger.Debug("[RELEASE_SEARCH_SERVICE] Creating SearchCriteria of type {0}", typeof(TSpec).Name);
            _logger.Debug("[RELEASE_SEARCH_SERVICE] Input author: '{0}' (ID: {1})", author?.Name ?? "NULL", author?.Id ?? -1);
            _logger.Debug("[RELEASE_SEARCH_SERVICE] Author has profiles - Audiobook: {0}, Ebook: {1}",
                author?.AudiobookQualityProfileId.HasValue == true ? "YES" : "NO",
                author?.EbookQualityProfileId.HasValue == true ? "YES" : "NO");

            var mediaTypes = books.Select(book => book.MediaType).ToHashSet();
            var spec = new TSpec
            {
                Books = books,
                Author = author,
                AuthorCatalog = GetAuthorCatalog(author, authorCatalog)
                    .Where(book => mediaTypes.Contains(book.MediaType))
                    .ToList(),
                MonitoredBooksOnly = monitoredBooksOnly,
                UserInvokedSearch = userInvokedSearch,
                InteractiveSearch = interactiveSearch
            };

            _logger.Debug("[RELEASE_SEARCH_SERVICE] SearchCriteria created with:");
            _logger.Debug("  - Books: {0}", books?.Count ?? 0);
            _logger.Debug("  - Author catalog: {0}", spec.AuthorCatalog?.Count ?? 0);
            _logger.Debug("  - Author: '{0}'", spec.Author?.Name ?? "NULL");
            _logger.Debug("  - Monitored books only: {0}", spec.MonitoredBooksOnly);
            _logger.Debug("  - Author.AudiobookQualityProfile: {0}",
                spec.Author?.AudiobookQualityProfileId.HasValue == true ? $"SET ('{spec.Author.AudiobookQualityProfile?.Value?.Name ?? "Unknown"}')" : "NULL");
            _logger.Debug("  - Author.EbookQualityProfile: {0}",
                spec.Author?.EbookQualityProfileId.HasValue == true ? $"SET ('{spec.Author.EbookQualityProfile?.Value?.Name ?? "Unknown"}')" : "NULL");
            _logger.Debug("  - UserInvokedSearch: {0}", spec.UserInvokedSearch);
            _logger.Debug("  - InteractiveSearch: {0}", spec.InteractiveSearch);

            return spec;
        }

        private List<Book> GetAuthorCatalog(Author author, List<Book> authorCatalog)
        {
            if (authorCatalog != null)
            {
                return authorCatalog;
            }

            // Cached author relationships can predate book monitoring or catalog changes.
            return author?.Id > 0 ? _bookService.GetBooksByAuthor(author.Id, onlyMonitoredEditions: true) : new List<Book>();
        }

        private async Task<List<DownloadDecision>> Dispatch(Func<IIndexer, Task<IList<ReleaseInfo>>> searchAction, SearchCriteriaBase criteriaBase)
        {
            var indexers = criteriaBase.InteractiveSearch ?
                _indexerFactory.InteractiveSearchEnabled() :
                _indexerFactory.AutomaticSearchEnabled();

            var requestedMediaType = SearchMediaTypeHelper.GetRequestedMediaType(criteriaBase);
            var mediaType = requestedMediaType ?? BookMediaType.Audiobook;

            var authorTags = criteriaBase?.Author?.GetTagsForMediaType(mediaType) ?? new HashSet<int>();

            // Filter indexers to untagged indexers and indexers with intersecting tags
            indexers = indexers.Where(i => i.Definition.Tags.Empty() || i.Definition.Tags.Intersect(authorTags).Any()).ToList();

            _logger.ProgressInfo("Searching indexers for {0}. {1} active indexers", criteriaBase, indexers.Count);

            // Log detailed search information
            _logger.Debug("[SEARCH_INITIATED] Type: {0}, Author: '{1}', Books: [{2}], Indexers: [{3}]",
                criteriaBase.InteractiveSearch ? "Interactive" : (criteriaBase.UserInvokedSearch ? "Manual" : "Automatic"),
                criteriaBase.Author?.Name ?? "Unknown",
                criteriaBase.Books != null ? string.Join(", ", criteriaBase.Books.Select(b => b.Title)) : "None",
                string.Join(", ", indexers.Select(i => i.Definition.Name)));

            var stopwatch = Stopwatch.StartNew();
            var tasks = indexers.Select(indexer => DispatchIndexer(searchAction, indexer, criteriaBase));

            var batch = await Task.WhenAll(tasks);
            _logger.Debug("Indexer requests for {0} completed in {1} ms", criteriaBase, stopwatch.ElapsedMilliseconds);

            var reports = batch.SelectMany(x => x).ToList();

            _logger.ProgressDebug("Total of {0} reports were found for {1} from {2} indexers", reports.Count, criteriaBase, indexers.Count);

            // Log raw results for debugging
            if (reports.Any())
            {
                _logger.Debug("[INDEXER_RAW_RESULTS] Total: {0} results", reports.Count);
                var sampleCount = Math.Min(reports.Count, 5); // Log first 5 results as sample
                for (var i = 0; i < sampleCount; i++)
                {
                    var report = reports[i];
                    _logger.Debug("  Result #{0}: Title='{1}', Indexer='{2}', Size={3}, PublishDate={4}, Author='{5}'",
                        i + 1,
                        report.Title,
                        report.Indexer,
                        report.Size,
                        report.PublishDate,
                        report.Author ?? "N/A");
                }

                if (reports.Count > sampleCount)
                {
                    _logger.Debug("  ... and {0} more results", reports.Count - sampleCount);
                }
            }

            if (indexers.Any())
            {
                var lastSearchTime = DateTime.UtcNow;
                _logger.Debug("Setting last search time to: {0}", lastSearchTime);

                criteriaBase.Books.ForEach(a => a.LastSearchTime = lastSearchTime);
                _bookService.UpdateLastSearchTime(criteriaBase.Books);
            }

            return EvaluateSearchReports(reports, criteriaBase);
        }

        internal List<DownloadDecision> EvaluateSearchReports(List<ReleaseInfo> reports, SearchCriteriaBase criteriaBase)
        {
            var requestedMediaType = SearchMediaTypeHelper.GetRequestedMediaType(criteriaBase);
            if (requestedMediaType.HasValue && criteriaBase?.Books?.Count == 1)
            {
                var originalCount = reports.Count;
                reports = FilterReportsByRequestedMediaType(reports, requestedMediaType.Value);
                var filteredOutCount = originalCount - reports.Count;

                if (filteredOutCount > 0)
                {
                    _logger.Debug("Filtered {0} cross-media releases for requested media type {1}", filteredOutCount, requestedMediaType.Value);
                }
            }

            return DeDupeDecisions(_makeDownloadDecision.GetSearchDecision(reports, criteriaBase).ToList());
        }

        private async Task<IList<ReleaseInfo>> DispatchIndexer(Func<IIndexer, Task<IList<ReleaseInfo>>> searchAction, IIndexer indexer, SearchCriteriaBase criteriaBase)
        {
            try
            {
                return await searchAction(indexer);
            }
            catch (Exception ex)
            {
                criteriaBase.IndexerStatistics.RecordFailure(indexer.Definition.Id);
                _logger.Error(ex, "Error while searching for {0}", criteriaBase);
            }

            return Array.Empty<ReleaseInfo>();
        }

        private List<DownloadDecision> DeDupeDecisions(List<DownloadDecision> decisions)
        {
            // De-dupe reports by guid so duplicate results aren't returned. Pick the one with the least rejections and higher indexer priority.
            return decisions.GroupBy(d => d.RemoteBook.Release.Guid)
                .Select(d => d.OrderBy(v => v.Rejections.Count()).ThenBy(v => v.RemoteBook?.Release?.IndexerPriority ?? IndexerDefinition.DefaultPriority).First())
                .ToList();
        }


        private List<ReleaseInfo> FilterReportsByRequestedMediaType(List<ReleaseInfo> reports, BookMediaType requestedMediaType)
        {
            return (reports ?? new List<ReleaseInfo>())
                .Where(report => IsCompatibleWithRequestedMediaType(report, requestedMediaType))
                .ToList();
        }

        private bool IsCompatibleWithRequestedMediaType(ReleaseInfo report, BookMediaType requestedMediaType)
        {
            var qualityModel = ParseQualityForMediaTypeDetection(report);
            var detectedMediaType = QualityMediaTypeHelper.DetectMediaType(qualityModel?.Quality, report);

            return !detectedMediaType.HasValue || detectedMediaType.Value == requestedMediaType;
        }

        private QualityModel ParseQualityForMediaTypeDetection(ReleaseInfo report)
        {
            var torrentInfo = report as TorrentInfo;
            if (torrentInfo?.FileType.IsNotNullOrWhiteSpace() == true && IsMAMIndexer(report.Indexer))
            {
                return QualityParser.ParseQualityFromFileType(torrentInfo.FileType, report.Title, (int)report.IndexerFlags, report.Indexer, QualityMediaTypeHelper.GetCategoryMediaType(report));
            }

            return QualityParser.ParseQuality(report.Title, null, report.Categories, report.Indexer, null, (int)report.IndexerFlags, QualityMediaTypeHelper.GetCategoryMediaType(report));
        }

        private static bool IsMAMIndexer(string indexerName)
        {
            return !string.IsNullOrWhiteSpace(indexerName) &&
                   (indexerName.Contains("MyAnonamouse", StringComparison.OrdinalIgnoreCase) ||
                    indexerName.Contains("MAM", StringComparison.OrdinalIgnoreCase));
        }
    }
}
