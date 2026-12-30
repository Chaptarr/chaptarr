using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Chaptarr.Api.V1.Author;
using Chaptarr.Api.V1.MediaTypes;
using Chaptarr.Api.V1.ProviderIds;
using Chaptarr.Http;
using Chaptarr.Http.Middleware;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.TPL;
using NzbDrone.Core.AuthorStats;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Commands;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Datastore.Events;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Download;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaCover.Commands;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Profiles.Metadata;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Validation;
using NzbDrone.Core.Validation.Paths;
using NzbDrone.Http.REST.Attributes;
using NzbDrone.SignalR;
using AuthorModel = NzbDrone.Core.Books.Author;

namespace Chaptarr.Api.V1.Books
{
    [V1ApiController]
	    public class BookController : BookControllerWithSignalR,
	        IHandle<BookGrabbedEvent>,
	        IHandle<BookEditedEvent>,
	        IHandle<BookUpdatedEvent>,
	        IHandle<BookDeletedEvent>,
            IHandle<LibraryIdentityChangedEvent>,
	        IHandle<BookImportedEvent>,
	        IHandle<ImportStageProgressEvent>,
	        IHandle<CommandExecutedEvent>,
	        IHandle<TrackImportedEvent>,
	        IHandle<BookFileDeletedEvent>
	    {
        private const int MaxBookshelfAuthorIds = 100;

        protected readonly IAuthorService _authorService;
        protected readonly IEditionService _editionService;
	        protected readonly IAddBookService _addBookService;
	        private readonly IEditionSelector _editionSelector;
	        protected readonly IManageCommandQueue _commandQueueManager;
	        protected readonly IRootFolderService _rootFolderService;
	        private readonly IMediaFileService _mediaFileService;
	        private readonly IEventAggregator _eventAggregator;
            private readonly IProviderAliasService _providerAliasService;
        private readonly IQualityProfileService _qualityProfileService;
	        private readonly Logger _logger;
	        private readonly object _importStateLock = new object();
	        private readonly HashSet<int> _activeImportCommands = new HashSet<int>();
            private readonly object _bookEditBroadcastLock = new object();
            private readonly HashSet<int> _pendingBookEditIds = new HashSet<int>();
            private bool _hasRepeatedBookEdit;
            private readonly Debouncer _bookEditBroadcastDebouncer;
            private readonly Debouncer _bookCatalogBroadcastDebouncer;

	        public BookController(IAuthorService authorService,
	                          IBookService bookService,
		                          IAddBookService addBookService,
	                          IEditionService editionService,
	                          IEditionSelector editionSelector,
	                          ISeriesBookLinkService seriesBookLinkService,
	                          IAuthorStatisticsService authorStatisticsService,
                          IMediaFileService mediaFileService,
                          IMapCoversToLocal coverMapper,
                          IUpgradableSpecification upgradableSpecification,
	                          IBroadcastSignalRMessage signalRBroadcaster,
	                          IManageCommandQueue commandQueueManager,
	                          IEventAggregator eventAggregator,
	                          IRootFolderService rootFolderService,
                          QualityProfileExistsValidator qualityProfileExistsValidator,
                          MetadataProfileExistsValidator metadataProfileExistsValidator,
                          Logger logger,
                          IProviderAliasService providerAliasService = null,
                            IQualityProfileService qualityProfileService = null)

        : base(bookService, seriesBookLinkService, authorStatisticsService, coverMapper, upgradableSpecification, signalRBroadcaster)
	        {
	            _authorService = authorService;
	            _editionService = editionService;
	            _editionSelector = editionSelector;
	            _addBookService = addBookService;
	            _commandQueueManager = commandQueueManager;
            _rootFolderService = rootFolderService;
            _mediaFileService = mediaFileService;
            _eventAggregator = eventAggregator;
            _logger = logger;
            _providerAliasService = providerAliasService;
            _qualityProfileService = qualityProfileService;
            _bookEditBroadcastDebouncer = new Debouncer(FlushPendingBookEdits, TimeSpan.FromMilliseconds(500), executeRestartsTimer: true);
            _bookCatalogBroadcastDebouncer = new Debouncer(() => BroadcastResourceChange(ModelAction.Sync), TimeSpan.FromMilliseconds(250));

            PostValidator.RuleFor(s => s.Author).Must(author =>
            {
                if (author == null)
                {
                    return false;
                }

                if (author.AudiobookQualityProfileId.HasValue || author.EbookQualityProfileId.HasValue || author.QualityProfileId.HasValue)
                {
                    return true;
                }

                // Existing authors may be posted without full profile details (e.g. from search results).
                // Allow the add to proceed so the stored author profiles can be used.
                if (author.Id > 0)
                {
                    if (TryGetAuthorById(author.Id) != null)
                    {
                        return true;
                    }
                }

                // If we have a provider foreign id and it matches a local author, allow it.
                // This keeps third-party clients compatible when posting minimal author objects.
                if (!author.ForeignAuthorId.IsNullOrWhiteSpace())
                {
                    var foreignId = author.ForeignAuthorId.Trim();
                    var idx = foreignId.IndexOf(':');
                    string provider = null;
                    var providerId = foreignId;

                    if (idx > 0)
                    {
                        provider = foreignId.Substring(0, idx);
                        providerId = foreignId.Substring(idx + 1).Trim();
                    }
                    else if (long.TryParse(foreignId, out _))
                    {
                        provider = "hc";
                    }

                    if (!provider.IsNullOrWhiteSpace() && !providerId.IsNullOrWhiteSpace() &&
                        ProviderAmbiguityHelper.FindAuthorProviderMatches(_authorService, _providerAliasService, provider, providerId, _logger).Any())
                    {
                        return true;
                    }
                }

                return false;
            })
		                         .WithMessage("At least one quality profile must be selected")
                                 .When(s => s.Author != null || s.AuthorId <= 0);

            // API clients may post only an authorId (no author object) for an author already in the library.
            PostValidator.RuleFor(s => s.AuthorId)
                         .Must(authorId => TryGetAuthorById(authorId) != null)
                         .WithMessage("Author with the given authorId does not exist")
                         .When(s => s.Author == null && s.AuthorId > 0);
	            PostValidator.RuleFor(s => s.Author.MetadataProfileId).SetValidator(metadataProfileExistsValidator)
                         .When(s => s.Author != null);
	            PostValidator.RuleFor(s => s.Author.AudiobookQualityProfileId)
	                         .SetValidator(qualityProfileExistsValidator.ForType(ProfileType.Audiobook))
	                         .When(s => s.Author?.AudiobookQualityProfileId.HasValue == true && s.Author.AudiobookQualityProfileId.Value > 0);
	            PostValidator.RuleFor(s => s.Author.EbookQualityProfileId)
	                         .SetValidator(qualityProfileExistsValidator.ForType(ProfileType.Ebook))
	                         .When(s => s.Author?.EbookQualityProfileId.HasValue == true && s.Author.EbookQualityProfileId.Value > 0);
	            PostValidator.RuleFor(s => s.Author.AudiobookMetadataProfileId)
	                         .SetValidator(metadataProfileExistsValidator.ForType(MetadataProfileType.Audiobook))
	                         .When(s => s.Author?.AudiobookMetadataProfileId.HasValue == true && s.Author.AudiobookMetadataProfileId.Value > 0);
	            PostValidator.RuleFor(s => s.Author.EbookMetadataProfileId)
	                         .SetValidator(metadataProfileExistsValidator.ForType(MetadataProfileType.Ebook))
	                         .When(s => s.Author?.EbookMetadataProfileId.HasValue == true && s.Author.EbookMetadataProfileId.Value > 0);
            PostValidator.RuleFor(s => s.Author.AudiobookRootFolderPath).IsValidPath()
		                         .When(s => s.Author != null && s.Author.Path.IsNullOrWhiteSpace() && !s.Author.AudiobookRootFolderPath.IsNullOrWhiteSpace());
            PostValidator.RuleFor(s => s.Author.EbookRootFolderPath).IsValidPath()
	                         .When(s => s.Author != null && s.Author.Path.IsNullOrWhiteSpace() && !s.Author.EbookRootFolderPath.IsNullOrWhiteSpace());
            PostValidator.RuleFor(s => s.Author.RootFolderPath).IsValidPath()
                             .When(s => s.Author != null && s.Author.Path.IsNullOrWhiteSpace() && !s.Author.RootFolderPath.IsNullOrWhiteSpace());
	        }


        private ActionResult GetProviderAmbiguityResult(ProviderAmbiguityResource ambiguity)
        {
            return ambiguity == null ? null : StatusCode(ProviderAmbiguityHelper.StatusCode, ambiguity);
        }

        private ActionResult GetAuthorProviderAmbiguityResult(string prefixedProviderId, string field, string operation)
        {
            return GetProviderAmbiguityResult(ProviderAmbiguityHelper.GetAuthorAmbiguity(
                _authorService,
                _providerAliasService,
                prefixedProviderId,
                field,
                _logger,
                operation));
        }

        private ActionResult GetAuthorProviderAmbiguityResult(string provider, string providerId, string field, string operation)
        {
            return GetProviderAmbiguityResult(ProviderAmbiguityHelper.GetAuthorAmbiguity(
                _authorService,
                _providerAliasService,
                provider,
                providerId,
                field,
                _logger,
                operation));
        }

        private ActionResult GetBookProviderAmbiguityResult(Book book, string field)
        {
            return GetProviderAmbiguityResult(ProviderAmbiguityHelper.GetBookAmbiguity(
                _bookService,
                book,
                field,
                _logger,
                "adding book"));
        }

        private ActionResult GetBookProviderAmbiguityResult(string provider, string providerId, BookMediaType mediaType, string field, string scope = "work")
        {
            return GetProviderAmbiguityResult(ProviderAmbiguityHelper.GetBookAmbiguity(
                _bookService,
                provider,
                providerId,
                mediaType,
                field,
                _logger,
                "importing book",
                scope));
        }

        private bool IsImportActive()
	        {
	            lock (_importStateLock)
	            {
	                return _activeImportCommands.Count > 0;
	            }
	        }

        private void QueueBookEditBroadcast(int bookId)
        {
            if (bookId <= 0)
            {
                return;
            }

            var firstInBurst = false;
            lock (_bookEditBroadcastLock)
            {
                firstInBurst = _pendingBookEditIds.Count == 0;
                _hasRepeatedBookEdit |= !_pendingBookEditIds.Add(bookId);
            }

            // Preserve an immediate row update for ordinary single-book edits. If more
            // edits arrive in the same burst, the debounced flush replaces hundreds of
            // fully-loaded row broadcasts with one collection sync.
            if (firstInBurst)
            {
                BroadcastResourceChange(ModelAction.Updated, bookId);
            }

            _bookEditBroadcastDebouncer.Execute();
        }

        internal void FlushPendingBookEdits()
        {
            try
            {
                int pendingCount;
                int repeatedBookId;
                lock (_bookEditBroadcastLock)
                {
                    pendingCount = _pendingBookEditIds.Count;
                    repeatedBookId = pendingCount == 1 && _hasRepeatedBookEdit ? _pendingBookEditIds.Single() : 0;
                    _pendingBookEditIds.Clear();
                    _hasRepeatedBookEdit = false;
                }

                if (pendingCount > 1)
                {
                    BroadcastResourceChange(ModelAction.Sync);
                }
                else if (repeatedBookId > 0)
                {
                    BroadcastResourceChange(ModelAction.Updated, repeatedBookId);
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "[UI-BROADCAST] Failed to flush pending Book updates");
            }
        }

	        [HttpPost("import")]
	        [ProducesResponseType(typeof(ProviderAmbiguityResource), ProviderAmbiguityHelper.StatusCode)]
	        public async Task<ActionResult> ImportBook([FromBody] BookImportResource importResource)
	        {
            try
            {
                _logger.Debug("[V1-BOOK-IMPORT] Starting import with foreignBookId: {0}, foreignAuthorId: {1}, mediaType: {2}",
                    importResource.ForeignBookId, importResource.ForeignAuthorId, importResource.MediaType);

                if (string.IsNullOrWhiteSpace(importResource.ForeignBookId) || string.IsNullOrWhiteSpace(importResource.ForeignAuthorId))
                {
                    throw new ValidationException(new[]
                    {
                        new ValidationFailure("ForeignIds", "foreignBookId and foreignAuthorId are required")
                    });
                }

                var facadeContext = HttpContext.GetReadarrFacadeContext();
                var prefixFailures = new List<ValidationFailure>();
                if (ReadarrFacadeProviderIdTranslator.RequiresProviderPrefix(importResource.ForeignBookId, facadeContext))
                {
                    prefixFailures.Add(new ValidationFailure("ForeignBookId", ReadarrFacadeProviderIdTranslator.ProviderPrefixRequiredMessage("foreignBookId")));
                }

                if (ReadarrFacadeProviderIdTranslator.RequiresProviderPrefix(importResource.ForeignAuthorId, facadeContext))
                {
                    prefixFailures.Add(new ValidationFailure("ForeignAuthorId", ReadarrFacadeProviderIdTranslator.ProviderPrefixRequiredMessage("foreignAuthorId")));
                }

                if (prefixFailures.Any())
                {
                    throw new ValidationException(prefixFailures);
                }

                var foreignBookId = ReadarrFacadeProviderIdTranslator.NormalizeBareProviderId(importResource.ForeignBookId, facadeContext);
                var foreignAuthorId = ReadarrFacadeProviderIdTranslator.NormalizeBareProviderId(importResource.ForeignAuthorId, facadeContext);

	                string bookProvider, bookId, authorProvider, authorId, editionProvider, editionId;
	                var bookValid = ProviderIdValidator.TryNormalize(foreignBookId, out _, out bookProvider, out bookId, out var bookErrorMessage);
	                var authorValid = ProviderIdValidator.TryNormalize(foreignAuthorId, out _, out authorProvider, out authorId, out var authorErrorMessage);
	                if (!bookValid || !authorValid)
	                {
	                    var details = new List<string>();
	                    if (!bookValid) details.Add($"foreignBookId: {bookErrorMessage}");
	                    if (!authorValid) details.Add($"foreignAuthorId: {authorErrorMessage}");

	                    throw new ValidationException(new[]
	                    {
	                        new ValidationFailure("ForeignIds", string.Join(" ", details))
	                    });
	                }

                var foreignEditionId = importResource.ForeignEditionId?.Trim().Trim('{', '}');
                if (!string.Equals(foreignEditionId, "0", StringComparison.OrdinalIgnoreCase) &&
                    ReadarrFacadeProviderIdTranslator.RequiresProviderPrefix(foreignEditionId, facadeContext))
                {
                    throw new ValidationException(new[]
                    {
                        new ValidationFailure("ForeignEditionId", ReadarrFacadeProviderIdTranslator.ProviderPrefixRequiredMessage("foreignEditionId"))
                    });
                }

                if (string.IsNullOrWhiteSpace(foreignEditionId) ||
                    foreignEditionId.Equals("0", StringComparison.OrdinalIgnoreCase))
                {
                    editionProvider = bookProvider;
                    editionId = "0";
                }
	                else
	                {
	                    var editionParts = foreignEditionId.Split(new[] { ':' }, 2);
	                    if (editionParts.Length == 1)
	                    {
	                        editionProvider = bookProvider;
	                        editionId = editionParts[0].Trim();
                    }
                    else if (editionParts.Length == 2)
                    {
                        editionProvider = editionParts[0].Trim().ToLowerInvariant();
                        editionId = editionParts[1].Trim();
                    }
                    else
                    {
                        throw new ValidationException(new[]
                        {
                            new ValidationFailure("ForeignEditionId", "Invalid edition ID format. Expected 'provider:id' or '0'")
                        });
                    }
	                }

	                if (editionId != "0" &&
	                    (!ProviderIdValidator.ValidPrefixes.Contains(editionProvider) || !ProviderIdValidator.IsValidId(editionId)))
	                {
	                    throw new ValidationException(new[]
	                    {
	                        new ValidationFailure("ForeignEditionId", $"Invalid edition ID. Expected {ProviderIdValidator.ValidPrefixesDisplay} with an alphanumeric id.")
	                    });
	                }

                var bookMediaType = MediaTypeParameterParser.ParseRequired(importResource.MediaType);

                var authorAmbiguity = GetAuthorProviderAmbiguityResult(authorProvider, authorId, "foreignAuthorId", "importing book");
                if (authorAmbiguity != null)
                {
                    return authorAmbiguity;
                }

                var bookAmbiguity = GetBookProviderAmbiguityResult(bookProvider, bookId, bookMediaType, "foreignBookId");
                if (bookAmbiguity != null)
                {
                    return bookAmbiguity;
                }

                if (editionId != "0")
                {
                    var editionAmbiguity = GetBookProviderAmbiguityResult(editionProvider, editionId, bookMediaType, "foreignEditionId", "edition");
                    if (editionAmbiguity != null)
                    {
                        return editionAmbiguity;
                    }
                }

                var authorMonitoring = importResource.AuthorMonitoring;
                var monitoring = AuthorController.ResolveImportMonitoring(new AuthorImportResource
                {
                    Monitor = authorMonitoring?.Monitor,
                    MonitorExisting = authorMonitoring?.MonitorExisting,
                    MonitorFuture = authorMonitoring?.MonitorFuture,
                    AudiobookMonitored = authorMonitoring?.AudiobookMonitored,
                    AudiobookMonitorNewItems = authorMonitoring?.AudiobookMonitorNewItems,
                    AudiobookMonitorExistingMode = authorMonitoring?.AudiobookMonitorExistingMode,
                    EbookMonitored = authorMonitoring?.EbookMonitored,
                    EbookMonitorNewItems = authorMonitoring?.EbookMonitorNewItems,
                    EbookMonitorExistingMode = authorMonitoring?.EbookMonitorExistingMode
                }, bookMediaType, legacySelectTargetsSpecificBook: true);
                var monitorMode = monitoring.MonitorExistingMode ?? MonitorTypes.SpecificBook;
                var monitorCurrentBook = monitorMode != MonitorTypes.None;
                var authorMonitored = monitoring.Monitored;
                var monitorNewItems = monitoring.MonitorNewItems;

                if (editionId != "0" && !string.Equals(editionProvider, bookProvider, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ValidationException(new[]
                    {
                        new ValidationFailure("ForeignEditionId",
                            "Edition provider must match book provider when a specific edition is provided.")
                    });
                }

                var bookToAdd = new Book
                {
                    Title = "Pending Import",
                    MediaType = bookMediaType,
                    Monitored = monitorCurrentBook,
                    AudiobookMonitored = bookMediaType == BookMediaType.Audiobook && monitorCurrentBook,
                    EbookMonitored = bookMediaType == BookMediaType.Ebook && monitorCurrentBook,
                    // This compatibility/import endpoint is automation-facing. A supplied Edition is an
                    // initial preference, not the explicit human preservation pin used by the id-route editor.
                    AnyEditionOk = true,
                    AddOptions = new AddBookOptions { SearchForNewBook = authorMonitoring?.SearchForMissing == true },
                    Editions = new List<Edition>()
                };

	                switch (bookProvider.ToLowerInvariant())
	                {
	                    case "hc":
	                        bookToAdd.HardcoverBookId = bookId;
	                        break;
	                    case "gr":
	                        bookToAdd.GoodreadsWorkId = bookId;
	                        break;
	                    case "ol":
	                        bookToAdd.OpenLibraryWorkId = bookId;
	                        break;
	                    case "gb":
	                        bookToAdd.Editions.Add(new Edition
	                        {
	                            GoogleBooksEditionId = ProviderIdHelper.StripPrefix(bookId),
	                            Monitored = true
	                        });
	                        break;
	                    case "az":
	                        var normalizedAsin = bookId?.Trim().ToUpperInvariant();
	                        var edition = new Edition
	                        {
	                            Asin = normalizedAsin,
	                            AudibleASIN = normalizedAsin,
	                            Monitored = true
	                        };
	                        bookToAdd.Editions.Add(edition);
	                        if (bookMediaType == BookMediaType.Audiobook)
	                        {
	                            bookToAdd.ForeignEditionId = $"az:{normalizedAsin}";
	                        }
	                        else
	                        {
	                            bookToAdd.ForeignEditionId = $"az:{normalizedAsin}";
	                        }
	                        break;
	                }

                var author = new NzbDrone.Core.Books.Author
                {
                    Name = importResource.AuthorName,
                    Monitored = authorMonitored == true,
                    AudiobookMonitored = bookMediaType == BookMediaType.Audiobook ? authorMonitored : null,
                    AudiobookMonitorNewItems = bookMediaType == BookMediaType.Audiobook ? monitorNewItems : null,
                    EbookMonitored = bookMediaType == BookMediaType.Ebook ? authorMonitored : null,
                    EbookMonitorNewItems = bookMediaType == BookMediaType.Ebook ? monitorNewItems : null,
                    AddOptions = new AddAuthorOptions
                    {
                        Monitor = monitorMode,
                        AudiobookMonitor = bookMediaType == BookMediaType.Audiobook ? monitorMode : null,
                        EbookMonitor = bookMediaType == BookMediaType.Ebook ? monitorMode : null,
                        Monitored = authorMonitored == true,
                        SearchForMissingBooks = authorMonitoring?.SearchForMissing == true
                    }
                };

	                switch (authorProvider.ToLowerInvariant())
	                {
	                    case "hc":
	                        author.HardcoverAuthorId = authorId;
	                        break;
	                    case "gr":
	                        author.GoodreadsAuthorId = authorId;
	                        break;
	                    case "ol":
	                        author.OpenLibraryAuthorId = authorId;
	                        break;
	                    case "gb":
	                        author.GoogleBooksAuthorId = authorId;
	                        break;
	                    case "az":
	                        author.AudnexusAuthorId = $"az:{authorId?.Trim().ToUpperInvariant()}";
	                        break;
	                }

                if (bookMediaType == BookMediaType.Audiobook)
                {
                    author.AudiobookRootFolderPath = importResource.RootFolder;
                    author.AudiobookQualityProfileId = importResource.QualityProfileId;
                    author.AudiobookMetadataProfileId = importResource.MetadataProfileId;
                }
                else
                {
                    author.EbookRootFolderPath = importResource.RootFolder;
                    author.EbookQualityProfileId = importResource.QualityProfileId;
                    author.EbookMetadataProfileId = importResource.MetadataProfileId;
                }

                bookToAdd.Author = author;

                if (editionId != "0")
                {
                    var edition = new Edition
                    {
                        ForeignEditionId = $"{editionProvider}:{editionId}",
                        Monitored = true
                    };
                    bookToAdd.Editions = new List<Edition> { edition };
                }

                EditionPinPolicy.MarkSelectionAsAutomatic(bookToAdd, bookToAdd.Editions);

                _logger.Debug("[V1-BOOK-IMPORT] Calling AddBookService with monitor mode: {0}, mediaType: {1}",
                    monitorMode, bookMediaType);

                var addedBook = await _addBookService.AddBook(bookToAdd);
                EnsureBookCover(addedBook.Id, "import");

                _logger.Info("[V1-BOOK-IMPORT] Successfully added book with ID: {0}", addedBook.Id);

                return Created("", new { id = addedBook.Id });
            }
            catch (ValidationException ex)
            {
                _logger.Error(ex, "[V1-BOOK-IMPORT] Validation error");
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "[V1-BOOK-IMPORT] Unexpected error during import");
                throw new ValidationException(new[]
                {
                    new ValidationFailure("Import", $"Failed to import book: {ex.Message}")
                });
            }
        }

        [HttpGet]
        public List<BookResource> GetBooks([FromQuery] int? authorId,
            [FromQuery] List<int> bookIds,
            [FromQuery] string bookId,
            [FromQuery] string titleSlug = null,
            [FromQuery] bool includeAllAuthorBooks = false,
            [FromQuery] string mediaType = null,
            [FromQuery] bool? monitored = null,
            [FromQuery] string include = null)
        {
            _logger.Debug("[API-PERFORMANCE] GetBooks called: authorId={0}, bookIds.Count={1}, bookId='{2}', titleSlug='{3}', mediaType='{4}', monitored={5}",
                authorId, bookIds?.Count ?? 0, bookId, titleSlug, mediaType, monitored);

            bookIds ??= new List<int>();

            if (!authorId.HasValue && !bookIds.Any() && bookId.IsNullOrWhiteSpace() && titleSlug.IsNullOrWhiteSpace())
            {
                var started = Stopwatch.GetTimestamp();

                var parsedMediaType = MediaTypeParameterParser.ParseOptional(mediaType);
                var normalizedMediaType = parsedMediaType.HasValue ? MediaTypeParameterParser.ToApiValue(parsedMediaType.Value) : null;

                // Load lean display/sync books: monitored edition only, no book files.
                var includeIndexMetadata = HttpContext?.GetReadarrFacadeContext() == null && IncludeRequested(include, "index", includeAll: false);
                var allBooks = _bookService.GetBooksForDisplay(null, normalizedMediaType);
                var authors = _authorService.GetAllAuthors().ToDictionary(x => x.Id);

                var validBooks = new List<Book>(allBooks.Count);
                foreach (var book in allBooks)
                {
                    if (authors.TryGetValue(book.AuthorId, out var author))
                    {
                        book.Author = author;
                        validBooks.Add(book);
                    }
                    else
                    {
                        _logger.Warn("Book '{0}' (ID: {1}) references missing author ID: {2}",
                            book.Title, book.Id, book.AuthorId);
                    }
                }

                // General /api/v1/book is a sync/index endpoint. Metadata profile pruning is enforced
                // at hydrate/refresh time; doing it again here would force all-edition loading.
                var filteredBooks = validBooks;
                var statsByBookId = BuildBookStatisticsById(_authorStatisticsService.AuthorStatistics(normalizedMediaType));

                // Apply monitored filter if requested.
                // Monitored view: show monitored books plus physical copies with files.
                // Unmonitored view: show all lean books.
                if (monitored.HasValue)
                {
                    if (monitored.Value)
                    {
                        filteredBooks = filteredBooks.Where(b => b.IsMonitored() || HasFiles(b, statsByBookId)).ToList();

                        _logger.Debug("[API-DEBUG] Monitored view for {0} (monitored OR has files): {1} books", mediaType ?? "general", filteredBooks.Count);
                    }
                    else
                    {
                        _logger.Debug("[API-DEBUG] All view (all books): {0} books", filteredBooks.Count);
                    }
                }

                var includeAuthor = IncludeRequested(include, "author");
                var resolveAuthor = includeAuthor && filteredBooks.Count > 0
                    ? CreateInventoryAuthorResolver(HttpContext?.GetReadarrFacadeContext())
                    : null;
                var resources = MapToResource(filteredBooks,
                    includeAuthor,
                    statsByBookId,
                    includeOverview: IncludeRequested(include, "overview"),
                    includeLinks: IncludeRequested(include, "links"),
                    resolveAuthor: resolveAuthor,
                    includeIndexMetadata: includeIndexMetadata);
                _logger.Info("[API-PERFORMANCE] General book inventory prepared: mediaType={0}, resultCount={1}, preparationMs={2:F0}",
                    normalizedMediaType ?? "all", resources.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return resources;
            }

            if (authorId.HasValue)
            {
                _logger.Debug("[API-PERFORMANCE] Taking AUTHOR-SPECIFIC PATH for authorId={0}, mediaType='{1}'", authorId.Value, mediaType);

                var parsedMediaType = MediaTypeParameterParser.ParseOptional(mediaType);
                var normalizedMediaType = parsedMediaType.HasValue ? MediaTypeParameterParser.ToApiValue(parsedMediaType.Value) : null;

                // Use the new display logic that handles multiple instances with media type filtering
                var displayBooks = _bookService.GetBooksForDisplay(authorId, normalizedMediaType);

                var author = _authorService.GetAuthor(authorId.Value);

                foreach (var book in displayBooks)
                {
                    book.Author = author;
                }

                var filteredBooks = displayBooks;
                var statsByBookId = BuildBookStatisticsById(displayBooks.Count == 0
                    ? Array.Empty<AuthorStatistics>()
                    : new[] { _authorStatisticsService.AuthorStatistics(authorId.Value, normalizedMediaType) });

                _logger.Debug("[API-DEBUG] GetBooksForDisplay returned {0} books", displayBooks.Count);

                // Log detailed book info before monitoring filter
                _logger.Debug("[API-DEBUG] Before monitoring filter - monitored param: {0}", monitored);
                foreach (var book in filteredBooks.Take(5)) // Log first 5 books
                {
                    _logger.Debug("[API-DEBUG] Book '{0}' (ID: {1}) - AudiobookMonitored: {2}, EbookMonitored: {3}, MediaType: {4}",
                        book.Title, book.Id, book.AudiobookMonitored, book.EbookMonitored, book.MediaType);
                }

                // Apply monitored filter if requested
                // Monitored view: Show monitored books + all physical copies (books with files)
                // Unmonitored view: show all local book rows.
                if (monitored.HasValue)
                {
                    if (monitored.Value)
                    {
                        filteredBooks = filteredBooks.Where(b => b.IsMonitored() || HasFiles(b, statsByBookId)).ToList();
                        _logger.Debug("[API-DEBUG] Monitored view for {0} (monitored OR has files): {1} books", mediaType ?? "general", filteredBooks.Count);
                    }
                    else
                    {
                        // All toggle OFF: Show ALL books (no additional filtering)
                        _logger.Debug("[API-DEBUG] All view (all books): {0} books", filteredBooks.Count);
                    }
                }

                var resources = MapToResource(filteredBooks, false, statsByBookId, includeOverview: true, includeLinks: true,
                    includeIndexMetadata: HttpContext?.GetReadarrFacadeContext() == null && IncludeRequested(include, "index", includeAll: false));

                return resources;
            }

            if (titleSlug.IsNotNullOrWhiteSpace())
            {
                var titleSlugBooks = ResolveTitleSlugQuery(titleSlug, mediaType);

                return MapFilteredBooksToResource(titleSlugBooks, monitored);
            }

            if (bookId.IsNotNullOrWhiteSpace())
            {
                var book = ResolveBookRouteToken(bookId, mediaType);

                if (book == null)
                {
                    return MapToResource(new List<Book>(), false);
                }

                if (includeAllAuthorBooks)
                {
                    var authorBooks = _bookService.GetBooksByAuthor(book.AuthorId);

                    return MapFilteredBooksToResource(authorBooks, monitored);
                }

                return MapFilteredBooksToResource(new List<Book> { book }, monitored);
            }

            var bookList = _bookService.GetBooks(bookIds);

            return MapFilteredBooksToResource(bookList, monitored);
        }

        private List<Book> ResolveTitleSlugQuery(string titleSlug, string mediaType)
        {
            var facadeContext = HttpContext.GetReadarrFacadeContext();
            var scopedMediaType = MediaTypeParameterParser.ParseOptional(mediaType);

            if (facadeContext != null && titleSlug.IsNotNullOrWhiteSpace() && titleSlug.All(char.IsDigit))
            {
                var provider = facadeContext.IsGoodreads ? "gr" : "hc";
                var providerId = provider + ":" + titleSlug.Trim();
                var matches = scopedMediaType.HasValue
                    ? _bookService.FindAllByWorkProviderId(provider, providerId, scopedMediaType.Value)
                    : new[] { BookMediaType.Audiobook, BookMediaType.Ebook }
                        .SelectMany(type => _bookService.FindAllByWorkProviderId(provider, providerId, type) ?? new List<Book>())
                        .ToList();

                var books = (matches ?? new List<Book>())
                    .Where(book => book != null)
                    .GroupBy(book => book.Id)
                    .Select(group => group.First())
                    .OrderBy(book => book.Id)
                    .ToList();
                if (books.Count > 0)
                {
                    var filesByEdition = _mediaFileService.GetFilesByBooks(books.Select(book => book.Id).ToList())
                        .ToLookup(file => file.EditionId);
                    foreach (var book in books)
                    {
                        foreach (var edition in book.Editions)
                        {
                            edition.BookFiles = filesByEdition[edition.Id].ToList();
                        }

                        book.BookFiles = book.Editions.SelectMany(edition => edition.BookFiles).ToList();
                    }
                }

                return books;
            }

            var routeMatch = ResolveBookRouteToken(titleSlug, mediaType);
            return routeMatch == null ? new List<Book>() : new List<Book> { routeMatch };
        }

        private Book ResolveBookRouteToken(string routeToken, string mediaType)
        {
            if (routeToken.IsNullOrWhiteSpace())
            {
                return null;
            }

            // Chaptarr-native route/API callers use the local numeric row id.
            if (int.TryParse(routeToken, out var bookIdInt))
            {
                return _bookService.GetBook(bookIdInt);
            }

            var scopedMediaType = MediaTypeParameterParser.ParseOptional(mediaType);

            // Readarr-compatible browser links use /book/{titleSlug}. Seerr builds those links
            // from the titleSlug returned by POST /api/v1/book, so resolve slugs here without
            // changing the canonical Chaptarr route shape.
            var slugMatches = _bookService.FindBySlug(routeToken);

            var matches = slugMatches;
            if (scopedMediaType.HasValue)
            {
                matches = matches
                    .Where(book => book.MediaType == scopedMediaType.Value)
                    .ToList();
            }

            if (!matches.Any() && scopedMediaType.HasValue && slugMatches.Any())
            {
                // Seerr stores one titleSlug per Readarr instance, but Chaptarr stores separate
                // audiobook/ebook rows. If the stored slug belongs to the sibling format, resolve
                // through provider identity rather than inventing a string/title match.
                var workKeys = slugMatches.SelectMany(BookIdentity.GetStableWorkProviderIdentityTokens)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(token => (Scope: "work", Provider: token.Split(':', 2)[0], Id: token)).ToList();
                var candidateIds = _bookService.FindBookIdsByProviderIds(workKeys).Values.SelectMany(ids => ids).Distinct().ToList();
                matches = _bookService.GetBooks(candidateIds)
                    .Where(candidate => candidate != null && candidate.MediaType == scopedMediaType.Value &&
                        slugMatches.Any(slugMatch => WorkIdMatcher.WorkProviderIdMatches(slugMatch, candidate))).ToList();

                if (matches.Any())
                {
                    _logger.Debug("[BOOK-SLUG-ROUTE] titleSlug='{0}' belonged to sibling media type. Resolved to {1} {2} row(s) by provider identity.",
                        routeToken,
                        matches.Count,
                        scopedMediaType.Value);
                }
            }

            if (!matches.Any())
            {
                _logger.Debug("[BOOK-SLUG-ROUTE] No book found for titleSlug='{0}', mediaType='{1}'", routeToken, mediaType ?? "any");
                return null;
            }

            if (matches.Count > 1)
            {
                _logger.Warn("[BOOK-SLUG-ROUTE] titleSlug='{0}', mediaType='{1}' matched {2} local books. Choosing the monitored/lowest-id row deterministically: {3}",
                    routeToken,
                    mediaType ?? "any",
                    matches.Count,
                    string.Join(", ", matches.Select(book => $"{book.Id}:{book.MediaType}:{book.Title}")));
            }

            var selected = matches
                .OrderByDescending(book => IsMonitoredForRouteScope(book, scopedMediaType))
                .ThenBy(book => book.Id)
                .FirstOrDefault();

            return selected == null ? null : _bookService.GetBook(selected.Id);
        }

        private static bool IsMonitoredForRouteScope(Book book, BookMediaType? mediaType)
        {
            if (book == null)
            {
                return false;
            }

            if (mediaType == BookMediaType.Audiobook)
            {
                return book.AudiobookMonitored;
            }

            if (mediaType == BookMediaType.Ebook)
            {
                return book.EbookMonitored;
            }

            return book.IsMonitored();
        }

        [HttpGet("{bookId:int}/siblings")]
        public ActionResult<BookSiblingDeleteInfoResource> GetBookSiblings(int bookId)
        {
            var book = _bookService.GetBook(bookId);
            if (book == null)
            {
                return NotFound();
            }

            if (book.AuthorId <= 0)
            {
                var currentFiles = _mediaFileService?.GetFilesByBooks(new List<int> { book.Id }) ?? new List<NzbDrone.Core.MediaFiles.BookFile>();

                return new BookSiblingDeleteInfoResource
                {
                    SiblingMediaType = ToMediaTypeName(GetOppositeMediaType(book.MediaType)),
                    CurrentBook = BuildBookDeleteDetail(book, currentFiles)
                };
            }

            var siblings = _bookService.GetBooksByAuthor(book.AuthorId)
                .Where(candidate =>
                    candidate != null &&
                    candidate.Id != book.Id &&
                    WorkIdMatcher.WorkProviderIdMatches(book, candidate))
                .OrderBy(candidate => candidate.Id)
                .ToList();

            var matchedBooks = new[] { book }.Concat(siblings).ToList();
            var matchedBookIds = matchedBooks.Select(candidate => candidate.Id).ToList();
            var filesByBookId = (_mediaFileService?.GetFilesByBooks(matchedBookIds) ?? new List<NzbDrone.Core.MediaFiles.BookFile>())
                .Where(file => file?.Edition != null)
                .GroupBy(file => file.Edition.BookId)
                .ToDictionary(group => group.Key, group => group.OrderBy(file => file.Path).ToList());

            var currentBookDetail = BuildBookDeleteDetail(book, filesByBookId.GetValueOrDefault(book.Id) ?? new List<NzbDrone.Core.MediaFiles.BookFile>());
            var siblingDetails = siblings
                .Select(sibling => BuildBookDeleteDetail(sibling, filesByBookId.GetValueOrDefault(sibling.Id) ?? new List<NzbDrone.Core.MediaFiles.BookFile>()))
                .ToList();
            var statsResource = BuildDeleteStatistics(siblingDetails);

            return new BookSiblingDeleteInfoResource
            {
                SiblingMediaType = GetMatchedSiblingMediaTypeName(book, siblings),
                BookIds = siblings.Select(candidate => candidate.Id).ToList(),
                CurrentBook = currentBookDetail,
                Siblings = siblingDetails,
                Statistics = statsResource,
                AudiobookCount = matchedBooks.Count(candidate => candidate.MediaType == BookMediaType.Audiobook),
                EbookCount = matchedBooks.Count(candidate => candidate.MediaType == BookMediaType.Ebook)
            };
        }

        private static BookSiblingStatisticsResource BuildDeleteStatistics(IEnumerable<BookSiblingDetailResource> details)
        {
            var files = details?
                .SelectMany(detail => detail.Files ?? new List<BookSiblingFileResource>())
                .ToList() ?? new List<BookSiblingFileResource>();

            return new BookSiblingStatisticsResource
            {
                BookFileCount = files.Count,
                SizeOnDisk = files.Sum(file => file.Size)
            };
        }

        private static BookSiblingDetailResource BuildBookDeleteDetail(Book book, List<NzbDrone.Core.MediaFiles.BookFile> files)
        {
            return new BookSiblingDetailResource
            {
                BookId = book.Id,
                MediaType = ToMediaTypeName(book.MediaType),
                Title = book.Title,
                Files = (files ?? new List<NzbDrone.Core.MediaFiles.BookFile>())
                    .Select(file => new BookSiblingFileResource
                    {
                        Path = file.Path,
                        Size = file.Size
                    })
                    .ToList()
            };
        }

        private static string GetMatchedSiblingMediaTypeName(Book book, List<Book> siblings)
        {
            var siblingTypes = siblings?
                .Select(candidate => candidate.MediaType)
                .Distinct()
                .ToList() ?? new List<BookMediaType>();

            if (siblingTypes.Count == 1)
            {
                return ToMediaTypeName(siblingTypes[0]);
            }

            return siblingTypes.Count > 1 ? "mixed" : ToMediaTypeName(GetOppositeMediaType(book.MediaType));
        }

        private static string ToMediaTypeName(BookMediaType mediaType)
        {
            return mediaType == BookMediaType.Ebook ? "ebook" : "audiobook";
        }

        private static BookMediaType GetOppositeMediaType(BookMediaType mediaType)
        {
            return mediaType == BookMediaType.Ebook ? BookMediaType.Audiobook : BookMediaType.Ebook;
        }

        [HttpGet("{bookId:int}")]
        public ActionResult<BookResource> GetBookById(int bookId)
        {
            var book = _bookService.GetBook(bookId);
            if (book == null)
            {
                return NotFound();
            }
            return MapToResource(book, true);
        }

        [HttpGet("buckets")]
        public ActionResult<NzbDrone.Core.Books.BookBucketResource> GetBookBuckets(
            [FromQuery] bool includeUnmonitored = true,
            [FromQuery] string sortKey = "title",
            [FromQuery] string sortDirection = "ASC",
            [FromQuery] string mediaType = null,
            [FromQuery] bool? downloaded = null,
            [FromQuery] bool? monitored = null,
            [FromQuery] bool? missing = null,
            [FromQuery] bool? wanted = null,
            [FromQuery] bool? library = null)
        {
            var started = Stopwatch.GetTimestamp();
            _logger.Debug("[API-INFINITE-SCROLL] GetBookBuckets called: includeUnmonitored={0}, sortKey={1}, sortDirection={2}, mediaType={3}, downloaded={4}, monitored={5}, missing={6}, wanted={7}, library={8}",
                includeUnmonitored, sortKey, sortDirection, mediaType, downloaded, monitored, missing, wanted, library);
            var normalizedMediaType = MediaTypeParameterParser.NormalizeOptional(mediaType);

            var buckets = _bookService.GetBookBuckets(sortKey, sortDirection, includeUnmonitored, normalizedMediaType, downloaded, monitored, missing, wanted, library);

            _logger.Debug("[API-INFINITE-SCROLL] Buckets returned: {0} total books, {1} buckets, preparationMs={2:F0}",
                buckets.TotalCount, buckets.Buckets?.Count ?? 0, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            return Ok(buckets);
        }

        [HttpGet("ids")]
        public ActionResult<List<int>> GetBookIds(
            [FromQuery] bool includeUnmonitored = true,
            [FromQuery] string mediaType = null,
            [FromQuery] bool? downloaded = null,
            [FromQuery] bool? monitored = null,
            [FromQuery] bool? missing = null,
            [FromQuery] bool? wanted = null,
            [FromQuery] bool? library = null,
            [FromQuery] bool searchEligibleOnly = false,
            [FromQuery] bool ordered = false,
            [FromQuery] string sortKey = null,
            [FromQuery] string sortDirection = null)
        {
            var started = Stopwatch.GetTimestamp();
            var normalizedMediaType = MediaTypeParameterParser.NormalizeOptional(mediaType);
            var ids = _bookService.GetBookIds(includeUnmonitored, normalizedMediaType, downloaded, monitored, missing, wanted, library, searchEligibleOnly, ordered, sortKey, sortDirection);

            _logger.Debug("[API-INFINITE-SCROLL] Book IDs returned: {0} ids, mediaType={1}, ordered={2}, sortKey={3}, searchEligibleOnly={4}, preparationMs={5:F0}",
                ids.Count, normalizedMediaType, ordered, sortKey, searchEligibleOnly, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            return Ok(ids);
        }

        [HttpGet("paged")]
        public ActionResult<PagedBookApiResource> GetBooksPaged(
            [FromQuery] int offset = 0,
            [FromQuery, global::System.ComponentModel.DataAnnotations.Range(1, PagedBookResource.MaxPageSize)] int pageSize = 200,
            [FromQuery] string sortKey = "cleanTitle",
            [FromQuery] string sortDirection = "ASC",
            [FromQuery] bool includeUnmonitored = false,
            [FromQuery] string mediaType = null,
            [FromQuery] bool? downloaded = null,
            [FromQuery] bool? monitored = null,
            [FromQuery] bool? missing = null,
            [FromQuery] bool? wanted = null,
            [FromQuery] string include = null,
            [FromQuery] bool? library = null)
        {
            var started = Stopwatch.GetTimestamp();
            _logger.Debug("[API-INFINITE-SCROLL] GetBooksPaged called: offset={0}, pageSize={1}, sortKey={2}, sortDirection={3}, includeUnmonitored={4}, mediaType={5}, downloaded={6}, monitored={7}, missing={8}, wanted={9}, library={10}",
                offset, pageSize, sortKey, sortDirection, includeUnmonitored, mediaType, downloaded, monitored, missing, wanted, library);
            var normalizedMediaType = MediaTypeParameterParser.NormalizeOptional(mediaType);

            if (offset < 0)
            {
                return BadRequest("Offset must be non-negative");
            }

            var pagedBooks = _bookService.GetBooksPaged(offset, pageSize, sortKey, sortDirection, includeUnmonitored, normalizedMediaType, downloaded, monitored, missing, wanted, library);
            var statsByBookId = _authorStatisticsService.GetBookStatistics(pagedBooks.Records.Select(book => book.Id))
                .ToDictionary(statistics => statistics.BookId);

            // Convert Book entities to BookResource
            var pagedResource = new PagedBookApiResource
            {
                Records = MapToResource(pagedBooks.Records,
                    IncludeRequested(include, "author"),
                    statsByBookId,
                    includeOverview: IncludeRequested(include, "overview"),
                    includeLinks: IncludeRequested(include, "links")),
                TotalCount = pagedBooks.TotalCount,
                Offset = pagedBooks.Offset,
                PageSize = pagedBooks.PageSize
            };

            _logger.Debug("[API-INFINITE-SCROLL] Paged response: {0} records, offset={1}, totalCount={2}, preparationMs={3:F0}",
                pagedResource.Records.Count, pagedResource.Offset, pagedResource.TotalCount, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            return Ok(pagedResource);
        }

        [HttpGet("shelf/authors")]
        public ActionResult<List<BookshelfAuthorCountResource>> GetBookshelfAuthors([FromQuery] string mediaType)
        {
            var started = Stopwatch.GetTimestamp();
            var parsedMediaType = MediaTypeParameterParser.ParseRequired(mediaType);
            var counts = _bookService.GetBookshelfAuthorCounts(parsedMediaType);

            var resources = counts.Select(count => new BookshelfAuthorCountResource
            {
                AuthorId = count.AuthorId,
                BookCount = count.BookCount
            }).ToList();
            _logger.Debug("[BOOKSHELF] Author counts returned: {0} authors, mediaType={1}, elapsedMs={2:F0}",
                resources.Count, parsedMediaType, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return resources;
        }

        [HttpGet("shelf")]
        public ActionResult<List<BookResource>> GetBookshelfBooks([FromQuery] List<int> authorIds, [FromQuery] string mediaType)
        {
            var started = Stopwatch.GetTimestamp();
            var parsedMediaType = MediaTypeParameterParser.ParseRequired(mediaType);
            var distinctAuthorIds = (authorIds ?? new List<int>()).Distinct().ToList();

            if (distinctAuthorIds.Count == 0 || distinctAuthorIds.Count > MaxBookshelfAuthorIds)
            {
                return BadRequest($"authorIds must contain between 1 and {MaxBookshelfAuthorIds} author IDs");
            }

            var books = _bookService.GetBooksForBookshelf(distinctAuthorIds, parsedMediaType);
            var statsByBookId = _authorStatisticsService.GetBookStatistics(books.Select(book => book.Id))
                .ToDictionary(statistics => statistics.BookId);

            var resources = MapToResource(books,
                includeAuthor: false,
                statsByBookId,
                includeOverview: false,
                includeLinks: false);
            _logger.Debug("[BOOKSHELF] Books returned: {0} books for {1} authors, mediaType={2}, elapsedMs={3:F0}",
                resources.Count, distinctAuthorIds.Count, parsedMediaType, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return resources;
        }

        [HttpGet("{id:int}/overview")]
        public object Overview(int id)
        {
            var monitoredEditions = _editionService.GetEditionsByBook(id).Where(x => x.Monitored).ToList();

            if (!monitoredEditions.Any())
            {
                // No monitored editions, return empty overview
                return new
                {
                    id,
                    overview = string.Empty
                };
            }

            // Handle edge case of multiple monitored editions (should be fixed by housekeeping)
            // For now, prefer audio format editions
            var audioFormats = new[] { "Audible Audio", "Audiobook", "Audio CD", "MP3 CD", "Audio Cassette" };
            var audioEdition = monitoredEditions.FirstOrDefault(e =>
                e.Format != null && audioFormats.Any(af => e.Format.Contains(af, StringComparison.OrdinalIgnoreCase)));

            var selectedEdition = audioEdition ?? monitoredEditions.First();

            return new
            {
                id,
                overview = selectedEdition.Overview ?? string.Empty
            };
        }

				        [RestPostById]
				        [ProducesResponseType(typeof(ProviderAmbiguityResource), ProviderAmbiguityHelper.StatusCode)]
				        [ProducesResponseType(typeof(ApiErrorResource), 422)]
				        [ProducesResponseType(typeof(PendingBookRequestResource), StatusCodes.Status202Accepted)]
			        public async Task<ActionResult<BookResource>> AddBook([FromQuery] string mediaType, [FromBody] BookResource bookResource)
			        {
			            try
			            {
		                if (_logger.IsDebugEnabled)
		                {
		                    _logger.Debug("[AddBook] Request received");
		                    _logger.Debug("[AddBook] Title: {0}", bookResource?.Title ?? "NULL");
		                    _logger.Debug("[AddBook] MediaType (body): {0}", bookResource?.MediaType ?? "NULL");
		                    _logger.Debug("[AddBook] MediaType (query): {0}", mediaType ?? "NULL");
		                    _logger.Debug("[AddBook] ForeignBookId: {0}", bookResource?.ForeignBookId ?? "NULL");
		                    _logger.Debug("[AddBook] HardcoverBookId: {0}", bookResource?.HardcoverBookId ?? "NULL");
		                    _logger.Debug("[AddBook] GoodreadsBookId: {0}", bookResource?.GoodreadsBookId ?? "NULL");
		                    _logger.Debug("[AddBook] Author.Id: {0}", bookResource?.Author?.Id ?? 0);
		                    _logger.Debug("[AddBook] Author.AuthorName: {0}", bookResource?.Author?.AuthorName ?? "NULL");
                    _logger.Debug("[AddBook] Author.AudiobookMonitored: {0}", bookResource?.Author?.AudiobookMonitored);
                    _logger.Debug("[AddBook] Author.EbookMonitored: {0}", bookResource?.Author?.EbookMonitored);
		                    _logger.Debug("[AddBook] Editions count: {0}", bookResource?.Editions?.Count ?? 0);
		                }

			                var requestedMediaType = !string.IsNullOrWhiteSpace(mediaType) ? mediaType : bookResource?.MediaType;
                            var facadeContext = HttpContext.GetReadarrFacadeContext();
                            PopulateAuthorFromAuthorId(bookResource, facadeContext);
                            var prefixFailures = GetNativePrefixFailures(bookResource, facadeContext);
                            if (prefixFailures.Any())
                            {
                                throw new ValidationException(prefixFailures);
                            }

			                requestedMediaType = MediaTypeParameterParser.ResolveWriteScope(requestedMediaType, facadeContext?.MediaType);
                if (requestedMediaType == null)
                {
                    var explicitAudio = AuthorResourceMapper.HasAudiobookSpecificSettings(bookResource?.Author);
                    var explicitEbook = AuthorResourceMapper.HasEbookSpecificSettings(bookResource?.Author);
                    if (!explicitAudio && !explicitEbook)
                    {
                        var rootPath = bookResource?.Author?.RootFolderPath;
                        var root = string.IsNullOrWhiteSpace(rootPath) ? null : _rootFolderService.GetBestRootFolder(rootPath);
                        var profileId = bookResource?.Author?.QualityProfileId;
                        var profileType = MediaTypeParameterParser.GetProfileType(profileId, _qualityProfileService);
                        requestedMediaType = MediaTypeParameterParser.InferWriteScope(root, null, profileType)
                            ?? MediaTypeParameterParser.InferWriteScope(null, TryGetExistingAuthor(bookResource?.Author));
                        if (requestedMediaType == null) return BadRequest(MediaTypeParameterParser.FormatRequiredMessage);
                    }
                    if (explicitAudio != explicitEbook)
                    {
                        requestedMediaType = explicitAudio ? "audiobook" : "ebook";
                    }
                }

                if (string.IsNullOrWhiteSpace(requestedMediaType))
			                {
	                    // Explicit per-format settings for both sides request both variants.
	                    // We reuse the same payload and invoke AddBook twice with the appropriate mediaType, but only for
	                    // media types that are actually configured (or already configured on the existing author).
		                    _logger.Debug("[AddBook] Explicit settings for both audiobook and ebook");

	                    NormalizeReadarrSingleFields(bookResource, wantAudiobook: true, wantEbook: true);
	                    var existingAuthor = TryGetExistingAuthor(bookResource?.Author);

	                    var canCreateAudiobook = MediaTypeParameterParser.HasConfiguredMediaSettings(bookResource?.Author, BookMediaType.Audiobook);
	                    var canCreateEbook = MediaTypeParameterParser.HasConfiguredMediaSettings(bookResource?.Author, BookMediaType.Ebook);

	                    var hasExistingAudiobook = MediaTypeParameterParser.HasConfiguredMediaSettings(existingAuthor, BookMediaType.Audiobook);
	                    var hasExistingEbook = MediaTypeParameterParser.HasConfiguredMediaSettings(existingAuthor, BookMediaType.Ebook);

	                    var shouldAddAudiobook = canCreateAudiobook || hasExistingAudiobook;
	                    var shouldAddEbook = canCreateEbook || hasExistingEbook;

	                    if (!shouldAddAudiobook && !shouldAddEbook)
	                    {
	                        return BadRequest("No media type is configured (audiobook/ebook). Configure at least one root folder + quality profile for this instance.");
	                    }

	                    var originalMediaType = bookResource?.MediaType;

			                    NzbDrone.Core.Books.Book firstAdded = null;
			                    var didFirstRefresh = false;
			                    int? pendingId = null;

			                    if (shouldAddAudiobook)
			                    {
			                        bookResource.MediaType = "audiobook";
			                        var model = bookResource.ToModel(facadeContext);
			                        if (IsMissingUpstreamProviderBookId(model))
			                        {
			                            _logger.Warn("[AddBlockedMissingForeignBookId] Blocking AddBook (audiobook) due to missing upstream provider book/work ID. Title='{0}' ForeignBookId='{1}' HardcoverBookId='{2}' GoodreadsBookId='{3}' GoodreadsWorkId='{4}' OpenLibraryWorkId='{5}' GoogleBooksId='{6}' ASIN='{7}' AudibleASIN='{8}'",
			                                bookResource?.Title ?? "NULL",
			                                bookResource?.ForeignBookId ?? "NULL",
			                                bookResource?.HardcoverBookId ?? "NULL",
			                                bookResource?.GoodreadsBookId ?? "NULL",
			                                bookResource?.GoodreadsWorkId ?? "NULL",
			                                bookResource?.OpenLibraryWorkId ?? "NULL",
			                                bookResource?.GoogleBooksId ?? "NULL",
			                                model?.ASIN ?? "NULL",
			                                model?.AudibleASIN ?? "NULL");

			                            return BadRequest("Cannot add book: missing upstream provider book/work ID (Hardcover/Goodreads/OpenLibrary/GoogleBooks).");
			                        }

					                        try
					                        {
					                            firstAdded = await _addBookService.AddBook(model, doRefresh: true);
					                            EnsureBookCover(firstAdded.Id, "create");
					                            didFirstRefresh = true;
					                        }
					                        catch (PendingBookRequestException ex)
					                        {
					                            pendingId = ex.PendingId;
					                        }
			                    }

			                    if (shouldAddEbook)
			                    {
			                        bookResource.MediaType = "ebook";
			                        var model = bookResource.ToModel(facadeContext);
			                        if (IsMissingUpstreamProviderBookId(model))
			                        {
			                            _logger.Warn("[AddBlockedMissingForeignBookId] Blocking AddBook (ebook) due to missing upstream provider book/work ID. Title='{0}' ForeignBookId='{1}' HardcoverBookId='{2}' GoodreadsBookId='{3}' GoodreadsWorkId='{4}' OpenLibraryWorkId='{5}' GoogleBooksId='{6}' ASIN='{7}' AudibleASIN='{8}'",
			                                bookResource?.Title ?? "NULL",
			                                bookResource?.ForeignBookId ?? "NULL",
			                                bookResource?.HardcoverBookId ?? "NULL",
			                                bookResource?.GoodreadsBookId ?? "NULL",
			                                bookResource?.GoodreadsWorkId ?? "NULL",
			                                bookResource?.OpenLibraryWorkId ?? "NULL",
			                                bookResource?.GoogleBooksId ?? "NULL",
			                                model?.ASIN ?? "NULL",
			                                model?.AudibleASIN ?? "NULL");

			                            return BadRequest("Cannot add book: missing upstream provider book/work ID (Hardcover/Goodreads/OpenLibrary/GoogleBooks).");
			                        }

					                        try
					                        {
					                            var ebook = await _addBookService.AddBook(model, doRefresh: !didFirstRefresh);
					                            EnsureBookCover(ebook.Id, "create");
					                            firstAdded ??= ebook;
					                        }
					                        catch (PendingBookRequestException ex)
					                        {
					                            pendingId ??= ex.PendingId;
					                        }
				                    }

	                    bookResource.MediaType = originalMediaType;

			                    if (pendingId.HasValue)
			                    {
			                        return Accepted(new PendingBookRequestResource
			                        {
			                            PendingId = pendingId.Value,
			                            Message = PendingBookRequestException.UserMessage
			                        });
			                    }

			                    return Created(firstAdded.Id);
	                }

	                if (!string.Equals(requestedMediaType, "audiobook", StringComparison.OrdinalIgnoreCase) &&
	                    !string.Equals(requestedMediaType, "ebook", StringComparison.OrdinalIgnoreCase))
	                {
	                    return BadRequest($"Invalid mediaType parameter: '{requestedMediaType}'. Valid values are: audiobook, ebook");
	                }

	                var resolvedLocalAuthor = bookResource?.Author?.Id > 0 ? TryGetAuthorById(bookResource.Author.Id) : null;
	                var addBookAuthorAmbiguity = GetAuthorProviderAmbiguityResult(AuthorProviderIdToDisambiguate(bookResource?.Author, resolvedLocalAuthor != null, facadeContext), "author.foreignAuthorId", "adding book");
	                if (addBookAuthorAmbiguity != null)
	                {
	                    return addBookAuthorAmbiguity;
	                }

	                // The ambiguity check was skipped because the id names a local author, so the rest of
	                // the add must also follow that author: a catalogue fallback that only sees a shared
	                // provider id could otherwise resolve it to a different author.
	                CarryResolvedLocalAuthorIdentity(bookResource?.Author, resolvedLocalAuthor, facadeContext);

	                NormalizeReadarrSingleFields(
	                    bookResource,
	                    wantAudiobook: string.Equals(requestedMediaType, "audiobook", StringComparison.OrdinalIgnoreCase),
	                    wantEbook: string.Equals(requestedMediaType, "ebook", StringComparison.OrdinalIgnoreCase));

			                // Apply query override (if provided) so the model maps to the correct BookMediaType.
			                bookResource.MediaType = requestedMediaType;

                        if (facadeContext != null && bookResource.Author != null)
                        {
                            var existingAuthor = TryGetExistingAuthor(bookResource.Author);
                            var requestedType = string.Equals(requestedMediaType, "ebook", StringComparison.OrdinalIgnoreCase)
                                ? BookMediaType.Ebook : BookMediaType.Audiobook;
                            ApplyFacadeBookRequestDefaults(bookResource.Author, existingAuthor, requestedType);
                        }

			                var modelToAdd = bookResource.ToModel(facadeContext);
			                if (IsMissingUpstreamProviderBookId(modelToAdd))
			                {
			                    _logger.Warn("[AddBlockedMissingForeignBookId] Blocking AddBook due to missing upstream provider book/work ID. Title='{0}' ForeignBookId='{1}' HardcoverBookId='{2}' GoodreadsBookId='{3}' GoodreadsWorkId='{4}' OpenLibraryWorkId='{5}' GoogleBooksId='{6}' ASIN='{7}' AudibleASIN='{8}'",
			                        bookResource?.Title ?? "NULL",
			                        bookResource?.ForeignBookId ?? "NULL",
			                        bookResource?.HardcoverBookId ?? "NULL",
			                        bookResource?.GoodreadsBookId ?? "NULL",
			                        bookResource?.GoodreadsWorkId ?? "NULL",
			                        bookResource?.OpenLibraryWorkId ?? "NULL",
			                        bookResource?.GoogleBooksId ?? "NULL",
			                        modelToAdd?.ASIN ?? "NULL",
			                        modelToAdd?.AudibleASIN ?? "NULL");

			                    return BadRequest("Cannot add book: missing upstream provider book/work ID (Hardcover/Goodreads/OpenLibrary/GoogleBooks).");
			                }

			                var addAmbiguity = GetBookProviderAmbiguityResult(modelToAdd, "book");
			                if (addAmbiguity != null)
			                {
			                    return addAmbiguity;
			                }

			                var book = await _addBookService.AddBook(modelToAdd, doRefresh: true);
			                EnsureBookCover(book.Id, "create");

			                return Created(book.Id);
				        }
			            catch (PendingBookRequestException ex)
			            {
			                return Accepted(new PendingBookRequestResource
			                {
			                    PendingId = ex.PendingId,
			                    Message = PendingBookRequestException.UserMessage
			                });
			            }
			            catch (ValidationException ex)
	            {
	                _logger.Error(ex, "[AddBook] Validation error");
	                foreach (var error in ex.Errors)
	                {
	                    _logger.Error("[AddBook] Validation error: {0} - {1}", error.PropertyName, error.ErrorMessage);
	                }
	                throw;
	            }
	            catch (Exception ex)
	            {
	                _logger.Error(ex, "[AddBook] Unexpected error");
	                throw;
		            }
		        }

        private static bool IsMissingUpstreamProviderBookId(NzbDrone.Core.Books.Book book)
        {
	            if (book == null)
	            {
	                return true;
	            }

	            return string.IsNullOrWhiteSpace(book.HardcoverBookId) &&
	                   string.IsNullOrWhiteSpace(book.GoodreadsWorkId) &&
	                   string.IsNullOrWhiteSpace(book.OpenLibraryWorkId) &&
                   !BookEditionIdentity.GetCanonicalEditionProviderIds(book).Any();
		        }

            private static List<ValidationFailure> GetNativePrefixFailures(BookResource bookResource, ReadarrFacadeContext facadeContext)
            {
                var failures = new List<ValidationFailure>();
                if (bookResource == null || facadeContext != null)
                {
                    return failures;
                }

                AddPrefixFailureIfBare(failures, "foreignBookId", bookResource.ForeignBookId);
                AddPrefixFailureIfBare(failures, "author.foreignAuthorId", bookResource.Author?.ForeignAuthorId);
                AddPrefixFailureIfBare(failures, "foreignEditionId", bookResource.ForeignEditionId, allowZero: true);

                foreach (var edition in bookResource.Editions ?? Enumerable.Empty<EditionResource>())
                {
                    AddPrefixFailureIfBare(failures, "editions.foreignEditionId", edition?.ForeignEditionId, allowZero: true);
                }

                return failures;
            }

            private static void AddPrefixFailureIfBare(List<ValidationFailure> failures, string field, string providerId, bool allowZero = false)
            {
                if (allowZero && string.Equals(providerId?.Trim(), "0", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                if (ReadarrFacadeProviderIdTranslator.RequiresProviderPrefix(providerId, facadeContext: null))
                {
                    failures.Add(new ValidationFailure(field, ReadarrFacadeProviderIdTranslator.ProviderPrefixRequiredMessage(field)));
                }
            }

			        private void EnsureBookCover(int bookId, string reason)
			        {
			            if (bookId <= 0)
			            {
			                return;
			            }

			            try
			            {
			                var book = _bookService.GetBook(bookId);
			                _logger.Debug("[CoverTrigger] reason={0} bookId={1}", reason ?? "unknown", bookId);
			                _coverMapper.EnsureBookCovers(book);
			                _eventAggregator?.PublishEvent(new MediaCoversUpdatedEvent(book));
			            }
			            catch (Exception ex)
			            {
			                _logger.Debug(ex, "Failed to ensure book cover for BookId={0} (reason={1})", bookId, reason ?? "unknown");
			            }
			        }

        private NzbDrone.Core.Books.Author TryGetAuthorById(int authorId)
        {
            if (authorId <= 0)
            {
                return null;
            }

            try
            {
                return _authorService.GetAuthor(authorId);
            }
            catch (NzbDrone.Core.Datastore.ModelNotFoundException)
            {
                return null;
            }
        }

        // Clients may identify an existing author by authorId alone. Give the rest of the add
        // flow the same minimal author object it already accepts from search results.
        private void PopulateAuthorFromAuthorId(BookResource bookResource, ReadarrFacadeContext facadeContext)
        {
            if (bookResource == null || bookResource.Author != null || bookResource.AuthorId <= 0)
            {
                return;
            }

            var existingAuthor = TryGetAuthorById(bookResource.AuthorId);
            if (existingAuthor == null)
            {
                return;
            }

            bookResource.Author = BuildAuthorReference(existingAuthor, facadeContext);
        }

        // A local author id already names the author, and the add flow resolves by id before any
        // provider id, so a provider id shared across authors' aliases must not reject the request.
        internal static string AuthorProviderIdToDisambiguate(global::Chaptarr.Api.V1.Author.AuthorResource author, bool resolvesToLocalAuthor, ReadarrFacadeContext facadeContext)
        {
            return resolvesToLocalAuthor
                ? null
                : ReadarrFacadeProviderIdTranslator.NormalizeBareProviderId(author?.ForeignAuthorId, facadeContext);
        }

        // Point the request's provider id at the resolved local author, so every later lookup
        // (including the author-catalogue fallback, which only sees a provider id) lands on that
        // author rather than another one that carries the same id as an alias. A supplied id that
        // is already one of the author's own is kept. Otherwise use the author's first id from a
        // provider the add flow can import from (hc, gr, ol, az), falling back to its preferred id.
        internal static void CarryResolvedLocalAuthorIdentity(global::Chaptarr.Api.V1.Author.AuthorResource author, NzbDrone.Core.Books.Author resolvedLocalAuthor, ReadarrFacadeContext facadeContext)
        {
            if (author == null || resolvedLocalAuthor == null)
            {
                return;
            }

            // Only the author's canonical ids: a stored remote token can canonically identify another author.
            var ownIds = NzbDrone.Core.Books.AuthorIdentity.GetProviderIdentityTokenList(new NzbDrone.Core.Books.Author
            {
                HardcoverAuthorId = resolvedLocalAuthor.HardcoverAuthorId,
                GoodreadsAuthorId = resolvedLocalAuthor.GoodreadsAuthorId,
                OpenLibraryAuthorId = resolvedLocalAuthor.OpenLibraryAuthorId,
                GoogleBooksAuthorId = resolvedLocalAuthor.GoogleBooksAuthorId,
                AudnexusAuthorId = resolvedLocalAuthor.AudnexusAuthorId
            });
            var supplied = ReadarrFacadeProviderIdTranslator.NormalizeBareProviderId(author.ForeignAuthorId, facadeContext);
            if (!string.IsNullOrWhiteSpace(supplied) && ownIds.Contains(supplied, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            var importable = ownIds.FirstOrDefault(id =>
                id.StartsWith("hc:", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("gr:", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("ol:", StringComparison.OrdinalIgnoreCase) ||
                id.StartsWith("az:", StringComparison.OrdinalIgnoreCase));
            var ownProviderId = importable ?? BuildAuthorReference(resolvedLocalAuthor, facadeContext).ForeignAuthorId;
            if (!string.IsNullOrWhiteSpace(ownProviderId))
            {
                author.ForeignAuthorId = ownProviderId;
            }
        }

        // This resource only feeds the add flow, so it carries the stored provider identity in its
        // native prefixed form. A facade projection would blank it when the author has no id in that
        // facade's dialect (e.g. only hc:123 behind /readarr/gr), and the add flow's fallbacks need it.
        internal static global::Chaptarr.Api.V1.Author.AuthorResource BuildAuthorReference(NzbDrone.Core.Books.Author existingAuthor, ReadarrFacadeContext facadeContext)
        {
            var existingResource = existingAuthor.ToResource(facadeContext);

            return new global::Chaptarr.Api.V1.Author.AuthorResource
            {
                Id = existingAuthor.Id,
                ForeignAuthorId = NzbDrone.Core.Books.AuthorIdentity.GetPreferredProviderId(existingAuthor) ?? existingResource.ForeignAuthorId,
                AuthorName = existingResource.AuthorName
            };
        }

			        private NzbDrone.Core.Books.Author TryGetExistingAuthor(global::Chaptarr.Api.V1.Author.AuthorResource authorResource)
			        {
		            if (authorResource == null)
		            {
		                return null;
		            }

		            if (authorResource.Id > 0)
		            {
		                try
		                {
		                    return _authorService.GetAuthor(authorResource.Id);
		                }
		                catch
		                {
		                    // ignore
		                }
		            }

                    var foreignAuthorId = ReadarrFacadeProviderIdTranslator.NormalizeBareProviderId(
                        authorResource.ForeignAuthorId?.Trim(), HttpContext.GetReadarrFacadeContext());
		            if (string.IsNullOrWhiteSpace(foreignAuthorId))
		            {
		                return null;
		            }

		            var idx = foreignAuthorId.IndexOf(':');
		            if (idx <= 0)
		            {
		                return null;
		            }

		            var prefix = foreignAuthorId.Substring(0, idx).Trim().ToLowerInvariant();
		            var id = foreignAuthorId.Substring(idx + 1).Trim();
		            if (string.IsNullOrWhiteSpace(id))
		            {
		                return null;
		            }

		            // Canonical provider prefixes only. Any long-form/unknown prefix is a contract violation
		            // and should be fixed upstream/client-side rather than tolerated here.
		            var provider = prefix switch
		            {
		                "hc" => "hc",
		                "gr" => "gr",
		                "ol" => "ol",
		                "gb" => "gb",
		                "az" => "az",
		                _ => null
		            };

		            if (provider == null)
		            {
		                return null;
		            }

		            var matches = ProviderAmbiguityHelper.FindAuthorProviderMatches(_authorService, _providerAliasService, provider, id, _logger);
		            return matches.Count == 1 ? matches[0] : null;
		        }

        internal static void ApplyFacadeBookRequestDefaults(
            global::Chaptarr.Api.V1.Author.AuthorResource requested,
            NzbDrone.Core.Books.Author existing,
            BookMediaType mediaType)
        {
            // Book requests initialize only their selected work; established author
            // monitoring stays unchanged on subsequent requests.
            var configured = MediaTypeParameterParser.HasConfiguredMediaSettings(existing, mediaType);
            var audiobook = mediaType == BookMediaType.Audiobook;
            var monitored = configured
                ? (audiobook ? existing.AudiobookMonitored : existing.EbookMonitored)
                : true;
            var newItems = configured
                ? (audiobook ? existing.AudiobookMonitorNewItems : existing.EbookMonitorNewItems)
                : NewItemMonitorTypes.None;
            var initial = MonitorTypes.None;

            requested.Monitored = monitored == true;
            requested.MonitorNewItems = newItems?.ToString().ToLowerInvariant();
            requested.AddOptions ??= new AddAuthorOptions();
            requested.AddOptions.Monitor = MonitorTypes.SpecificBook;
            requested.AddOptions.SearchForMissingBooks = false;
            if (audiobook)
            {
                requested.AudiobookMonitored = monitored;
                requested.AudiobookMonitorNewItems = newItems;
                requested.AddOptions.AudiobookMonitor = initial;
            }
            else
            {
                requested.EbookMonitored = monitored;
                requested.EbookMonitorNewItems = newItems;
                requested.AddOptions.EbookMonitor = initial;
            }
        }

        private List<BookResource> MapFilteredBooksToResource(List<Book> books, bool? monitored)
        {
            if (monitored != true || books.Count == 0)
            {
                return MapToResource(books, false);
            }

            var statistics = books.All(book => book.AuthorId == books[0].AuthorId)
                ? new[] { _authorStatisticsService.AuthorStatistics(books[0].AuthorId) }
                : _authorStatisticsService.AuthorStatistics(books.Select(book => book.AuthorId)).ToArray();
            var statsByBookId = BuildBookStatisticsById(statistics);
            var libraryBooks = books.Where(book => book.IsMonitored() || HasFiles(book, statsByBookId)).ToList();
            return MapToResource(libraryBooks, false, statsByBookId, includeOverview: true, includeLinks: true);
        }

        private static bool HasFiles(Book book, IReadOnlyDictionary<int, BookStatistics> statsByBookId)
        {
            return book != null &&
                   ((statsByBookId != null && statsByBookId.TryGetValue(book.Id, out var stats) && stats?.BookFileCount > 0) ||
                    (book.LazyBookFiles?.IsLoaded == true && book.HasFiles) ||
                    (book.LazyEditions?.IsLoaded == true && book.Editions?.Any(edition => edition.BookFiles?.Any() == true) == true));
        }

        private static Func<AuthorModel, AuthorResource> CreateInventoryAuthorResolver(ReadarrFacadeContext facadeContext)
        {
            // Use only the canonical author objects supplied to this response, never value equality.
            var resources = new Dictionary<AuthorModel, AuthorResource>(ReferenceEqualityComparer.Instance);
            return author =>
            {
                if (!resources.TryGetValue(author, out var resource))
                {
                    resource = author.ToResource(facadeContext);
                    resources.Add(author, resource);
                }

                return resource;
            };
        }

        private static bool IncludeRequested(string include, string token, bool includeAll = true)
        {
            if (string.IsNullOrWhiteSpace(include) || string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            return include
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Any(x => (includeAll && x.Equals("all", StringComparison.OrdinalIgnoreCase)) ||
                          x.Equals(token, StringComparison.OrdinalIgnoreCase));
        }

		        private static bool HasAnyMediaSettings(global::Chaptarr.Api.V1.Author.AuthorResource author, BookMediaType mediaType)
	        {
	            if (author == null)
	            {
	                return false;
	            }

	            return mediaType == BookMediaType.Audiobook
	                ? author.AudiobookQualityProfileId.HasValue ||
	                  author.AudiobookMetadataProfileId.HasValue ||
	                  !string.IsNullOrWhiteSpace(author.AudiobookRootFolderPath)
	                : author.EbookQualityProfileId.HasValue ||
	                  author.EbookMetadataProfileId.HasValue ||
	                  !string.IsNullOrWhiteSpace(author.EbookRootFolderPath);
	        }

	        private static MediaTypeSettings GetMediaSettings(RootFolder rootFolder, BookMediaType mediaType)
	        {
	            return mediaType == BookMediaType.Audiobook
	                ? rootFolder?.GetAudiobookSettings()
	                : rootFolder?.GetEbookSettings();
	        }

	        private static bool ShouldFillSiblingFromMixedRoot(global::Chaptarr.Api.V1.Author.AuthorResource author, RootFolder requestedRootFolder, BookMediaType siblingMediaType)
	        {
	            if (requestedRootFolder?.FolderType != FolderType.Mixed ||
	                requestedRootFolder.DefaultSyncMonitoredAcrossFormats != true ||
	                HasAnyMediaSettings(author, siblingMediaType))
	            {
	                return false;
	            }

	            return GetMediaSettings(requestedRootFolder, siblingMediaType)?.QualityProfileId.HasValue == true;
	        }

        private static void ValidateRequestedRootFolder(string path, RootFolder rootFolder, BookMediaType mediaType)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            // An explicit destination must not be silently replaced by a usable default elsewhere.
            var type = mediaType == BookMediaType.Audiobook ? FolderType.Audiobook : FolderType.Ebook;
            var label = mediaType == BookMediaType.Audiobook ? "audiobook" : "ebook";
            var error = rootFolder == null
                ? $"Selected root folder '{path}' is not configured in Chaptarr"
                : !RootFolderDefaultResolver.IsCompatibleRootFolder(rootFolder, type)
                    ? $"Selected root folder '{path}' does not support {label} books"
                    : !RootFolderSettingsResolver.HasRequiredProfiles(GetMediaSettings(rootFolder, mediaType))
                        ? $"Selected root folder '{path}' requires both an {label} quality profile and metadata profile"
                        : null;
            if (error != null)
            {
                throw new ValidationException(new[] { new ValidationFailure($"author.{label}RootFolderPath", error) });
            }
        }

	        private void NormalizeReadarrSingleFields(BookResource bookResource, bool wantAudiobook, bool wantEbook)
	        {
	            var author = bookResource?.Author;
	            if (author == null)
		            {
		                return;
		            }

		            var rootFolders = _rootFolderService.All() ?? new List<RootFolder>();

		            RootFolder rootFolderByPath = null;
		            if (!string.IsNullOrWhiteSpace(author.RootFolderPath))
		            {
		                rootFolderByPath = rootFolders.FirstOrDefault(root => root.Path.PathEquals(author.RootFolderPath));
		            }

		            if (wantAudiobook)
            {
                author.AudiobookQualityProfileId ??= author.QualityProfileId;
                author.AudiobookMetadataProfileId ??= author.MetadataProfileId;
            }
            if (wantEbook)
            {
                author.EbookQualityProfileId ??= author.QualityProfileId;
                author.EbookMetadataProfileId ??= author.MetadataProfileId;
            }

            RootFolder audiobookRootFolder = null;
            if (!string.IsNullOrWhiteSpace(author.AudiobookRootFolderPath))
            {
                audiobookRootFolder = rootFolders.FirstOrDefault(root => root.Path.PathEquals(author.AudiobookRootFolderPath));
            }

            if (wantAudiobook)
            {
                ValidateRequestedRootFolder(
                    string.IsNullOrWhiteSpace(author.AudiobookRootFolderPath) ? author.RootFolderPath : author.AudiobookRootFolderPath,
                    string.IsNullOrWhiteSpace(author.AudiobookRootFolderPath) ? rootFolderByPath : audiobookRootFolder,
                    BookMediaType.Audiobook);
            }

            if (audiobookRootFolder == null && RootFolderSettingsResolver.HasRequiredProfiles(rootFolderByPath?.GetAudiobookSettings()))
            {
                audiobookRootFolder = rootFolderByPath;
            }

            audiobookRootFolder ??= rootFolders.FirstOrDefault(rf =>
                RootFolderDefaultResolver.IsCompatibleRootFolder(rf, FolderType.Audiobook) &&
                RootFolderSettingsResolver.HasRequiredProfiles(rf.GetAudiobookSettings()));

            RootFolder ebookRootFolder = null;
            if (!string.IsNullOrWhiteSpace(author.EbookRootFolderPath))
            {
                ebookRootFolder = rootFolders.FirstOrDefault(root => root.Path.PathEquals(author.EbookRootFolderPath));
            }

            if (wantEbook)
            {
                ValidateRequestedRootFolder(
                    string.IsNullOrWhiteSpace(author.EbookRootFolderPath) ? author.RootFolderPath : author.EbookRootFolderPath,
                    string.IsNullOrWhiteSpace(author.EbookRootFolderPath) ? rootFolderByPath : ebookRootFolder,
                    BookMediaType.Ebook);
            }

            if (ebookRootFolder == null && RootFolderSettingsResolver.HasRequiredProfiles(rootFolderByPath?.GetEbookSettings()))
            {
                ebookRootFolder = rootFolderByPath;
            }

            ebookRootFolder ??= rootFolders.FirstOrDefault(rf =>
                RootFolderDefaultResolver.IsCompatibleRootFolder(rf, FolderType.Ebook) &&
                RootFolderSettingsResolver.HasRequiredProfiles(rf.GetEbookSettings()));

	            var requestedAudiobookRootFolder = !string.IsNullOrWhiteSpace(author.AudiobookRootFolderPath)
	                ? rootFolders.FirstOrDefault(root => root.Path.PathEquals(author.AudiobookRootFolderPath))
	                : rootFolderByPath;
	            var requestedEbookRootFolder = !string.IsNullOrWhiteSpace(author.EbookRootFolderPath)
	                ? rootFolders.FirstOrDefault(root => root.Path.PathEquals(author.EbookRootFolderPath))
	                : rootFolderByPath;

	            var fillAudiobookSettings = wantAudiobook;
	            var fillEbookSettings = wantEbook;

	            if (HttpContext.GetReadarrFacadeContext() == null && wantAudiobook &&
	                !wantEbook &&
	                ShouldFillSiblingFromMixedRoot(author, requestedAudiobookRootFolder, BookMediaType.Ebook))
	            {
	                ebookRootFolder = requestedAudiobookRootFolder;
	                fillEbookSettings = true;
	            }

	            if (HttpContext.GetReadarrFacadeContext() == null && wantEbook &&
	                !wantAudiobook &&
	                ShouldFillSiblingFromMixedRoot(author, requestedEbookRootFolder, BookMediaType.Audiobook))
	            {
	                audiobookRootFolder = requestedEbookRootFolder;
	                fillAudiobookSettings = true;
	            }

	            // Fill missing per-type profile IDs from the root folder defaults (when requested).
	            if (fillAudiobookSettings)
	            {
	                var settings = audiobookRootFolder?.GetAudiobookSettings();
	                if (!author.AudiobookQualityProfileId.HasValue && settings?.QualityProfileId.HasValue == true)
	                {
		                    author.AudiobookQualityProfileId = settings.QualityProfileId;
		                }
		                if (!author.AudiobookMetadataProfileId.HasValue && settings?.MetadataProfileId.HasValue == true)
		                {
		                    author.AudiobookMetadataProfileId = settings.MetadataProfileId;
	                }
	            }

	            if (fillEbookSettings)
	            {
	                var settings = ebookRootFolder?.GetEbookSettings();
	                if (!author.EbookQualityProfileId.HasValue && settings?.QualityProfileId.HasValue == true)
	                {
		                    author.EbookQualityProfileId = settings.QualityProfileId;
		                }
		                if (!author.EbookMetadataProfileId.HasValue && settings?.MetadataProfileId.HasValue == true)
		                {
		                    author.EbookMetadataProfileId = settings.MetadataProfileId;
		                }
		            }

		            // Only set per-type root folders when that media type is actually configured.
		            if (author.AudiobookQualityProfileId.HasValue)
		            {
		                if (string.IsNullOrWhiteSpace(author.AudiobookRootFolderPath))
		                {
		                    if (!string.IsNullOrWhiteSpace(author.RootFolderPath) && audiobookRootFolder == rootFolderByPath)
		                    {
		                        author.AudiobookRootFolderPath = author.RootFolderPath;
		                    }
		                    else
		                    {
		                        author.AudiobookRootFolderPath = audiobookRootFolder?.Path;
		                    }
		                }
		            }
		            else
		            {
		                author.AudiobookRootFolderPath = null;
		                author.AudiobookMetadataProfileId = null;
		            }

		            if (author.EbookQualityProfileId.HasValue)
		            {
		                if (string.IsNullOrWhiteSpace(author.EbookRootFolderPath))
		                {
		                    if (!string.IsNullOrWhiteSpace(author.RootFolderPath) && ebookRootFolder == rootFolderByPath)
		                    {
		                        author.EbookRootFolderPath = author.RootFolderPath;
		                    }
		                    else
		                    {
		                        author.EbookRootFolderPath = ebookRootFolder?.Path;
		                    }
		                }
		            }
		            else
		            {
		                author.EbookRootFolderPath = null;
		                author.EbookMetadataProfileId = null;
		            }

		            // The legacy Readarr/Seerr single fields are input shims only. At this point they have
		            // been resolved into media-specific settings; leaving RootFolderPath populated lets
		            // AuthorResource.ToModel() expand an ebook-only root back into audiobook state.
		            author.RootFolderPath = null;
		            author.QualityProfileId = null;
		            author.MetadataProfileId = null;
		        }

		        // Readarr/Seerr compatibility: Readarr updates books via PUT /api/v1/book (no id in route)
        // with the book id included in the request body.
        [HttpPut]
        public ActionResult<BookResource> UpdateBookByBody([FromBody] BookResource bookResource)
        {
            return UpdateBookInternal(bookResource, pinExplicitEditionChange: false);
        }

        [RestPutById]
        public ActionResult<BookResource> UpdateBook([FromBody] BookResource bookResource)
        {
            return UpdateBookInternal(bookResource, pinExplicitEditionChange: true);
        }

        private ActionResult<BookResource> UpdateBookInternal(BookResource bookResource, bool pinExplicitEditionChange)
        {
            var facadeContext = HttpContext.GetReadarrFacadeContext();
            var prefixFailures = GetNativePrefixFailures(bookResource, facadeContext);
            if (prefixFailures.Any())
            {
                throw new ValidationException(prefixFailures);
            }

            var book = _bookService.GetBook(bookResource.Id);
            var beforeMonitoredEditionId = book?.Editions?.SingleOrDefault(e => e != null && e.Monitored)?.Id;
            var beforeAnyEditionOk = book.AnyEditionOk;
            var beforeMonitoring = (book.AudiobookMonitored, book.EbookMonitored);
            var beforeEditions = book.Editions.ToDictionary(edition => edition.Id);
            var beforeSelection = book.Editions.ToDictionary(edition => edition.Id, edition => (edition.Monitored, edition.ManualAdd));

            var model = bookResource.ToModel(book, facadeContext);
            var explicitEditionSelectionChange = ShouldPinExplicitEditionSelection(pinExplicitEditionChange, beforeMonitoredEditionId, model?.Editions);
            var shouldPinExplicitEditionSelection = !bookResource.AnyEditionOkSpecified && explicitEditionSelectionChange;

            // Repair needs the same file evidence as insertion and housekeeping, loaded once.
            var repairFileCounts = model.Editions.Count(edition => edition.Monitored) == 1
                ? null
                : _mediaFileService.GetFilesByBook(model.Id).GroupBy(file => file.EditionId)
                    .ToDictionary(group => group.Key, group => group.Count());
            _editionSelector.EnsureSingleMonitoredEdition(model.Editions, repairFileCounts, model.MediaType, model.AnyEditionOk);
            if (shouldPinExplicitEditionSelection)
            {
                model.AnyEditionOk = false;
            }
            var afterMonitoredEditionId = model.Editions.SingleOrDefault(e => e != null && e.Monitored)?.Id;

            var applyFacadeMonitoring = ShouldApplyFacadeSpecificBookMonitoring(
                facadeContext, model.MediaType, bookResource.Monitored);
            if (applyFacadeMonitoring)
            {
                // A book-row request changes only book-row selections; the author-side gate is
                // an independent setting. Matching sibling rows follow format sync when enabled.
                model.AddOptions ??= new AddBookOptions();
                model.AddOptions.AddType = BookAddType.Manual;
                // The scoped monitoring writer validates roots and applies format sync.
                (model.AudiobookMonitored, model.EbookMonitored) = beforeMonitoring;
            }

            var editionUpdates = model.Editions.Where(edition => !edition.Equals(beforeEditions[edition.Id]) ||
                beforeSelection[edition.Id] != (edition.Monitored, edition.ManualAdd)).ToList();
            var relinkFiles = pinExplicitEditionChange && !model.AnyEditionOk && afterMonitoredEditionId is > 0 &&
                (explicitEditionSelectionChange || beforeAnyEditionOk);
            var selectedEdition = afterMonitoredEditionId.HasValue ? beforeEditions.GetValueOrDefault(afterMonitoredEditionId.Value) : null;
            var classifyFiles = relinkFiles && model.MediaType == BookMediaType.Audiobook &&
                EditionReadingFormat.IsAudiobook(selectedEdition?.ReadingFormatId);
            var resetRecordingType = !beforeAnyEditionOk && model.AnyEditionOk && model.MediaType == BookMediaType.Audiobook;
            var recordingCorrection = classifyFiles
                ? AudioProductionDetector.IsDramatizedEdition(selectedEdition) ? AudioProductionCorrection.NonStandard : AudioProductionCorrection.Standard
                : resetRecordingType ? AudioProductionCorrection.Automatic : AudioProductionCorrection.Unchanged;
            var correctionElapsedMs = 0d;
            (int Relinked, int Reclassified) correctedFiles = default;
            _bookService.UpdateBook(model, editionUpdates, applyFacadeMonitoring ? facadeContext.MediaType : null,
                (relinkFiles || resetRecordingType) ? (connection, transaction) =>
                {
                    var correctionStarted = Stopwatch.GetTimestamp();
                    correctedFiles = _mediaFileService.RelinkAndClassifyFilesByBook(model.Id, relinkFiles ? afterMonitoredEditionId : null,
                        model.MediaType, recordingCorrection, connection, transaction);
                    correctionElapsedMs = Stopwatch.GetElapsedTime(correctionStarted).TotalMilliseconds;
                } : null);
            if (correctedFiles.Relinked > 0 || correctedFiles.Reclassified > 0)
            {
                _logger.Info("Edition correction: BookId={0}, EditionId={1}, filesRelinked={2}, filesReclassified={3}, recordingClass={4}, elapsedMs={5:F1}",
                    model.Id, afterMonitoredEditionId, correctedFiles.Relinked, correctedFiles.Reclassified,
                    recordingCorrection, correctionElapsedMs);
            }
            else if (relinkFiles || resetRecordingType)
            {
                _logger.Debug("Edition correction unchanged: BookId={0}, EditionId={1}, recordingClass={2}, elapsedMs={3:F1}",
                    model.Id, afterMonitoredEditionId, recordingCorrection, correctionElapsedMs);
            }

            if (beforeMonitoredEditionId != afterMonitoredEditionId)
            {
                EnsureBookCover(model.Id, "editionSwitch");
            }

            BroadcastResourceChange(ModelAction.Updated, model.Id);

            return Accepted(model.Id);
        }

        internal static bool ShouldApplyFacadeSpecificBookMonitoring(
            ReadarrFacadeContext facadeContext,
            BookMediaType bookMediaType,
            bool requestedMonitored)
        {
            if (facadeContext == null || !requestedMonitored)
            {
                return false;
            }

            return (bookMediaType == BookMediaType.Audiobook &&
                    string.Equals(facadeContext.MediaType, "audiobook", StringComparison.OrdinalIgnoreCase)) ||
                   (bookMediaType == BookMediaType.Ebook &&
                    string.Equals(facadeContext.MediaType, "ebook", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool ShouldPinExplicitEditionSelection(bool pinExplicitEditionChange, int? beforeMonitoredEditionId, IEnumerable<Edition> submittedEditions)
        {
            return pinExplicitEditionChange && IsExplicitEditionSelectionChange(beforeMonitoredEditionId, submittedEditions);
        }

        internal static bool IsExplicitEditionSelectionChange(int? beforeMonitoredEditionId, IEnumerable<Edition> submittedEditions)
        {
            var submittedMonitoredEditionIds = submittedEditions?
                .Where(e => e != null && e.Monitored)
                .Select(e => e.Id)
                .OrderBy(id => id)
                .ToList() ?? new List<int>();

            return submittedMonitoredEditionIds.Count == 1 &&
                   (!beforeMonitoredEditionId.HasValue || beforeMonitoredEditionId.Value != submittedMonitoredEditionIds[0]);
        }

        [RestDeleteById]
        [ProducesResponseType(200)]
        [ProducesResponseType(typeof(ApiErrorResource), 409)]
        public void DeleteBook(int id, bool deleteFiles = false, bool addImportListExclusion = false, bool applyToBothFormats = false)
        {
            var scope = MediaTypeParameterParser.ParseDeletionScope(applyToBothFormats, HttpContext.GetReadarrFacadeContext()?.MediaType);
            if (scope.HasValue && _bookService.GetBook(id).MediaType != scope.Value)
            {
                throw new NzbDroneClientException(HttpStatusCode.Conflict,
                    "The book belongs to a different media type than this base URL. Nothing was changed.");
            }

            _bookService.DeleteBook(id, deleteFiles, addImportListExclusion, applyToBothFormats);
        }

        [HttpPost("{id}/downloadmedia")]
        public IActionResult DownloadBookMedia(int id, bool forceDownload = false)
        {
            var book = _bookService.GetBook(id);

            if (book == null)
            {
                return NotFound();
            }

            _commandQueueManager.Push(new DownloadBookMediaCommand(id, forceDownload));

            return Accepted();
        }

        [HttpPut("monitor")]
        public IActionResult SetBooksMonitored([FromBody] BooksMonitoredResource resource)
        {
            if (resource.BookIds is { Count: 1 })
            {
                _bookService.SetBookMonitored(resource.BookIds[0], resource.Monitored);
            }
            else
            {
                _bookService.SetMonitored(resource.BookIds, resource.Monitored);
            }

            return Accepted(MapToResource(_bookService.GetBooks(resource.BookIds), false));
        }

        [HttpPost("{id}/editions/wanted")]
        public ActionResult<BookResource> AddWantedEdition(int id, [FromBody] AddWantedEditionRequest request)
        {
            if (request == null || request.EditionId <= 0)
            {
                throw new ValidationException(new[] { new ValidationFailure("EditionId", "EditionId is required") });
            }

            var (wantedBook, existingCopy) = _bookService.AddWantedEditionCopy(id, request.EditionId);
            if (!existingCopy)
            {
                EnsureBookCover(wantedBook.Id, "wantedEdition");
                if (request.SearchForNewBook)
                {
                    _commandQueueManager.Push(new BookSearchCommand(new List<int> { wantedBook.Id }), trigger: CommandTrigger.Manual);
                }

                BroadcastResourceChange(ModelAction.Updated, wantedBook.Id);
            }

            var resource = MapToResource(_bookService.GetBook(wantedBook.Id), true);
            resource.ExistingCopy = existingCopy;
            return resource;
        }

        [NonAction]
        public void Handle(BookGrabbedEvent message)
        {
            foreach (var book in message.Book.GetBooksMatchingReleaseMediaType())
            {
                var resource = MapToResource(book, false);
                resource.Grabbed = true;

                BroadcastResourceChange(ModelAction.Updated, resource);
            }
        }

        [NonAction]
        public void Handle(BookEditedEvent message)
        {
            if (message.IsSingleMonitorToggle)
            {
                // Independent monitor clicks can publish their exact rows without invalidating a collection.
                BroadcastResourceChange(ModelAction.Updated, message.Book.Id);
                return;
            }

            QueueBookEditBroadcast(message.Book.Id);
        }

        [NonAction]
        public void Handle(BookUpdatedEvent message)
        {
            // See Handle(BookEditedEvent): broadcast a fully loaded resource.
            BroadcastResourceChange(ModelAction.Updated, message.Book.Id);
        }

        [NonAction]
        public void Handle(LibraryIdentityChangedEvent message)
        {
            try
            {
                foreach (var id in message.RemovedBookIds)
                    BroadcastResourceChange(ModelAction.Deleted, new BookResource { Id = id });
                var survivors = message.BookIds.Except(message.RemovedBookIds).ToList();
                if (survivors.Count > 0)
                    foreach (var resource in MapToResource(_bookService.GetBooks(survivors), false, includeIndexMetadata: true))
                        BroadcastResourceChange(ModelAction.Updated, resource);
            }
            finally
            {
                QueueBookCatalogSync();
            }
        }

        [NonAction]
        public void Handle(BookDeletedEvent message)
        {
            BroadcastResourceChange(ModelAction.Deleted, message.Book.ToResource());
        }

        private void QueueBookCatalogSync()
        {
            // The import completion and command cleanup paths already send a collection sync.
            if (!IsImportActive())
            {
                _bookCatalogBroadcastDebouncer.Execute();
            }
        }

	        [NonAction]
	        public void Handle(BookImportedEvent message)
	        {
	            if (IsImportActive())
	            {
	                return;
	            }

                var bookId = message.Book?.Id
                    ?? message.ImportedBooks?
                        .Select(file => file?.Edition?.BookId ?? file?.Edition?.Book?.Id ?? 0)
                        .FirstOrDefault(id => id > 0)
                    ?? 0;

                if (bookId > 0)
                {
                    BroadcastResourceChange(ModelAction.Updated, bookId);
                }
	        }

        [NonAction]
        public void Handle(TrackImportedEvent message)
        {
            var bookId = message.BookInfo?.Book?.Id
                ?? message.ImportedBook?.Edition?.BookId
                ?? message.ImportedBook?.Edition?.Book?.Id
                ?? 0;

            if (bookId > 0)
            {
                BroadcastResourceChange(ModelAction.Updated, bookId);
            }
        }

	        [NonAction]
	        public void Handle(BookFileDeletedEvent message)
	        {
	            if (IsImportActive())
	            {
	                return;
	            }

	            if (message.Reason == DeleteMediaFileReason.Upgrade)
	            {
	                return;
	            }

            BroadcastResourceChange(ModelAction.Updated, MapToResource(message.BookFile.Edition.Book, true));
        }

	        [NonAction]
	        public void Handle(ImportStageProgressEvent message)
	        {
	            if (!message.CommandId.HasValue)
	            {
	                return;
	            }

	            lock (_importStateLock)
	            {
	                if (message.Stage == ImportStage.ImportComplete)
	                {
	                    _activeImportCommands.Remove(message.CommandId.Value);
	                }
	                else
	                {
	                    _activeImportCommands.Add(message.CommandId.Value);
	                }
	            }

		            if (message.Stage == ImportStage.ImportComplete)
		            {
		                // Avoid expensive per-file broadcasts during import; resync once when the import finishes.
		                BroadcastResourceChange(ModelAction.Sync);
		            }
		        }

	        [NonAction]
	        public void Handle(CommandExecutedEvent message)
	        {
	            var commandId = message?.Command?.Id ?? 0;
	            if (commandId <= 0)
	            {
	                return;
	            }

	            var shouldSync = false;
	            lock (_importStateLock)
	            {
	                if (_activeImportCommands.Remove(commandId))
	                {
	                    shouldSync = _activeImportCommands.Count == 0;
	                }
	            }

	            if (shouldSync)
	            {
	                BroadcastResourceChange(ModelAction.Sync);
	            }
	        }
	    }
	}
