using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using Chaptarr.Api.V1.MediaTypes;
using Chaptarr.Http;
using Chaptarr.Http.REST;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Events;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.BookImport.Services;
using NzbDrone.Core.MediaFiles.BookImport.Manual;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.RootFolders;
using NzbDrone.Http.REST.Attributes;
using NzbDrone.SignalR;
using BadRequestException = NzbDrone.Core.Exceptions.BadRequestException;
using HttpStatusCode = System.Net.HttpStatusCode;

namespace Chaptarr.Api.V1.BookFiles
{
    [V1ApiController]
    public class BookFileController : RestControllerWithSignalR<BookFileResource, BookFile>,
                                 IHandle<BookFileAddedEvent>,
                                 IHandle<BookFileUpdatedEvent>,
                                 IHandle<BookFilesAddedEvent>,
                                 IHandle<ImportSummaryEvent>,
                                 IHandle<ImportStageProgressEvent>,
                                 IHandle<CommandExecutedEvent>,
                                 IHandle<BookFileDeletedEvent>
    {
        private readonly IMediaFileService _mediaFileService;
        private readonly IManualImportReplacementFiles _deletionPreview;
        private readonly IDeleteMediaFiles _mediaFileDeletionService;
        private readonly IMetadataTagService _metadataTagService;
        private readonly IAuthorService _authorService;
        private readonly IBookService _bookService;
	        private readonly IUpgradableSpecification _upgradableSpecification;
	        private readonly IRootFolderService _rootFolderService;
	        private readonly Logger _logger;
	        private readonly object _authorBroadcastLock = new object();
	        private int? _lastBroadcastAuthorId;
	        private readonly object _importStateLock = new object();
	        private readonly HashSet<int> _activeImportCommands = new HashSet<int>();

        public BookFileController(IBroadcastSignalRMessage signalRBroadcaster,
                               IMediaFileService mediaFileService,
                               IDeleteMediaFiles mediaFileDeletionService,
                               IMetadataTagService metadataTagService,
                               IAuthorService authorService,
                               IBookService bookService,
                               IUpgradableSpecification upgradableSpecification,
                               IRootFolderService rootFolderService,
                               Logger logger,
                               IManualImportReplacementFiles deletionPreview)
            : base(signalRBroadcaster)
        {
            _mediaFileService = mediaFileService;
            _deletionPreview = deletionPreview;
            _mediaFileDeletionService = mediaFileDeletionService;
            _metadataTagService = metadataTagService;
            _authorService = authorService;
            _bookService = bookService;
            _upgradableSpecification = upgradableSpecification;
            _rootFolderService = rootFolderService;
            _logger = logger;
        }

        private BookFileResource MapToResource(BookFile bookFile)
        {
            if (bookFile.EditionId > 0 && bookFile.Author != null)
            {
                return bookFile.ToResource(bookFile.Author, _upgradableSpecification);
            }
            else
            {
                return bookFile.ToResource();
            }
        }

        private List<BookFileResource> MapUnmappedResources(List<BookFile> files)
        {
            var resources = files.ConvertAll(MapToResource);

            try
            {
                var resourcesById = resources.ToDictionary(resource => resource.Id);
                var units = BookImportUnitGroupingService.BuildUnmappedUnits(
                    files,
                    path => _rootFolderService?.GetBestRootFolderPath(path));

                foreach (var unit in units)
                {
                    foreach (var file in unit.Files)
                    {
                        if (!resourcesById.TryGetValue(file.Id, out var resource))
                        {
                            continue;
                        }

                        resource.ImportUnitKey = unit.Key;
                        resource.ImportUnitRoot = unit.RootPath;
                    }
                }
            }
            catch (Exception ex)
            {
                // Resource mapping already assigned a unique per-file fallback. Never let a
                // grouping failure turn the entire unmapped page into a 500 response.
                _logger.Warn(ex, "Failed to build unmapped import units; returning per-file units");
            }

            return resources;
        }

        private void EnsureAuthorLoaded(BookFile bookFile)
        {
            if (bookFile == null) return;

            // Ensure Author is loaded if we have an Edition
            if (bookFile.Author == null && bookFile.EditionId > 0)
            {
                var books = _bookService.GetBooksByFileIds(new[] { bookFile.Id });
                if (books.Any())
                {
                    var book = books.First();
                    bookFile.Author = _authorService.GetAuthor(book.AuthorId);
                }
            }
        }

        private void BroadcastUpdated(BookFile bookFile)
        {
            EnsureAuthorLoaded(bookFile);
            BroadcastResourceChange(ModelAction.Updated, MapToResource(bookFile));
        }

	        private bool ShouldBroadcastForAuthor(int? authorId)
	        {
	            if (!authorId.HasValue || authorId.Value <= 0)
	            {
	                return false;
	            }

	            lock (_authorBroadcastLock)
	            {
	                if (_lastBroadcastAuthorId != authorId.Value)
	                {
	                    _lastBroadcastAuthorId = authorId.Value;
	                    return true;
	                }

	                return false;
	            }
	        }

	        private bool IsImportActive()
	        {
	            lock (_importStateLock)
	            {
	                return _activeImportCommands.Count > 0;
	            }
	        }

        private void TryBroadcastForFile(BookFile bookFile)
        {
            EnsureAuthorLoaded(bookFile);
            var authorId = bookFile?.Author?.Id;
            if (ShouldBroadcastForAuthor(authorId))
            {
                _logger.Debug("[UI-BROADCAST] Author changed to '{0}' (ID: {1}); broadcasting update once for this author", bookFile?.Author?.Name, authorId);
                BroadcastResourceChange(ModelAction.Updated, MapToResource(bookFile));
            }
            else
            {
                _logger.Debug("[UI-BROADCAST] Skipping broadcast for author '{0}' (ID: {1}); already current", bookFile?.Author?.Name, authorId);
            }
        }

        protected override BookFileResource GetResourceById(int id)
        {
            var bookFile = _mediaFileService.Get(id);
            var resource = MapToResource(bookFile);
            if (resource == null || string.IsNullOrWhiteSpace(resource.Path))
            {
                return resource;
            }

            // Prefer persisted tags from DB; fall back to disk read for legacy files without AllTags
            if (bookFile?.AllTags != null && bookFile.AllTags.Count > 0)
            {
                resource.Tags = TagExclusionPolicy.WithoutLegacyId3Placeholders(bookFile.AllTags);
            }
            else
            {
                try
                {
                    var fileInfo = new global::System.IO.Abstractions.FileSystem().FileInfo.FromFileName(resource.Path);
                    resource.Tags = fileInfo.Exists
                        ? _metadataTagService.ReadAllTags(fileInfo) ?? new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Failed to read tags for book file: {0}", resource.Path);
                    resource.Tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                }
            }

            return resource;
        }

        [HttpGet]
        public List<BookFileResource> GetBookFiles(int? authorId, [FromQuery] List<int> bookFileIds, [FromQuery(Name = "bookId")] List<int> bookIds, bool? unmapped, string mediaType = null)
        {
            _logger.Debug($"[BOOKFILE-API] GetBookFiles called - authorId: {authorId}, bookIds: [{string.Join(",", bookIds)}], bookFileIds: [{string.Join(",", bookFileIds)}], unmapped: {unmapped}, mediaType: {mediaType}");
            var normalizedMediaType = MediaTypeParameterParser.NormalizeOptional(mediaType);
            
            if (!authorId.HasValue && !bookFileIds.Any() && !bookIds.Any() && !unmapped.HasValue)
            {
                throw new BadRequestException("authorId, bookId, bookFileIds or unmapped must be provided");
            }

            if (unmapped.HasValue && unmapped.Value)
            {
                var files = normalizedMediaType == null
                    ? _mediaFileService.GetUnmappedFiles()
                    : _mediaFileService.GetUnmappedFiles(normalizedMediaType);
                return MapUnmappedResources(files);
            }

            if (authorId.HasValue && !bookIds.Any())
            {
                var author = _authorService.GetAuthor(authorId.Value);

                // Use mediaType filtering if provided
                if (normalizedMediaType != null)
                {
                    return _mediaFileService.GetFilesByAuthorAndMediaType(authorId.Value, normalizedMediaType).ConvertAll(f => f.ToResource(author, _upgradableSpecification));
                }

                return _mediaFileService.GetFilesByAuthor(authorId.Value).ConvertAll(f => f.ToResource(author, _upgradableSpecification));
            }

            if (bookIds.Any())
            {
                var booksById = _bookService.FindExistingBookRows(bookIds).ToDictionary(book => book.Id);
                var authorsById = _authorService.GetExistingAuthors(booksById.Values.Select(book => book.AuthorId)).ToDictionary(author => author.Id);
                var result = new List<BookFileResource>();
                foreach (var bookId in bookIds)
                {
                    if (!booksById.TryGetValue(bookId, out var book)) throw new ModelNotFoundException(typeof(Book), bookId);
                    if (!authorsById.TryGetValue(book.AuthorId, out var bookAuthor)) throw new ModelNotFoundException(typeof(NzbDrone.Core.Books.Author), book.AuthorId);
                    var bookFiles = _mediaFileService.GetFilesByBook(book.Id);
                    _logger.Debug($"[BOOKFILE-API] Found {bookFiles.Count} files for bookId: {bookId} (Book: {book.Title} by {bookAuthor?.Name})");
                    result.AddRange(bookFiles.ConvertAll(f => f.ToResource(bookAuthor, _upgradableSpecification)));
                }

                _logger.Debug($"[BOOKFILE-API] Returning {result.Count} total files for {bookIds.Count} books");
                return result;
            }
            else
            {
                // trackfiles will come back with the author already populated
                var bookFiles = _mediaFileService.Get(bookFileIds);
                return bookFiles.ConvertAll(e => MapToResource(e));
            }
        }

        [RestPutById]
        public ActionResult<BookFileResource> SetQuality([FromBody] BookFileResource bookFileResource)
        {
            var bookFile = _mediaFileService.Get(bookFileResource.Id);
            if (bookFileResource.Quality != null)
            {
                bookFile.Quality = bookFileResource.Quality;
            }
            if (bookFileResource.AudioProductionOverrideSpecified)
            {
                bookFile.AudioProductionOverride = bookFileResource.AudioProductionOverride;
            }
            _mediaFileService.Update(bookFile);
            return Accepted(bookFile.Id);
        }

        [HttpPut("editor")]
        public IActionResult SetQuality([FromBody] BookFileListResource resource)
        {
            var bookFiles = _mediaFileService.Get(resource.BookFileIds);

            foreach (var bookFile in bookFiles)
            {
                if (resource.Quality != null)
                {
                    bookFile.Quality = resource.Quality;
                }
                if (resource.AudioProductionOverrideSpecified)
                {
                    bookFile.AudioProductionOverride = resource.AudioProductionOverride;
                }
            }

            _mediaFileService.Update(bookFiles);

            return Accepted(bookFiles.ConvertAll(f => f.ToResource(bookFiles.First().Author, _upgradableSpecification)));
        }

        [HttpPost("deletepreview")]
        public BookFileDeletePreviewResource PreviewDeleteBookFiles([FromBody] BookFileDeletePreviewRequest resource)
        {
            var ids = resource?.BookFileIds?.Distinct().ToList() ?? new List<int>();
            var bookIds = resource?.BookIds?.Distinct().ToList() ?? new List<int>();
            if ((ids.Count == 0) == (bookIds.Count == 0) || ids.Concat(bookIds).Any(id => id <= 0))
            {
                throw new BadRequestException("Select book files or books to preview their deletion.");
            }

            var files = bookIds.Count > 0 ? _mediaFileService.GetFilesByBooks(bookIds) : _mediaFileService.Get(ids);
            if (bookIds.Count == 0 && files.Count != ids.Count)
            {
                throw new NzbDroneClientException(HttpStatusCode.NotFound, "A selected book file no longer exists. Reload the file list.");
            }

            // Reuse replacement's ownership checks: managed replicas and linked, unshared
            // sidecars only. This request never changes files or library records.
            var roots = _rootFolderService.All();
            return new BookFileDeletePreviewResource
            {
                Files = _deletionPreview.DescribeForDeletion(files),
                HasCalibreFiles = files.Any(file => _rootFolderService.GetBestRootFolder(file.Path, roots)?.IsCalibreLibrary == true)
            };
        }

        [RestDeleteById]
        public void DeleteBookFile(int id)
        {
            // The Calibre id must still belong to the library when the file is deleted.
            using var calibreLibraryUse = CalibreLibraryLock.Shared.BeginUse();
            var bookFile = _mediaFileService.Get(id);

            if (bookFile == null)
            {
                throw new NzbDroneClientException(HttpStatusCode.NotFound, "Book file not found");
            }

            if (bookFile.EditionId > 0 && bookFile.Author != null)
            {
                _mediaFileDeletionService.DeleteTrackFile(bookFile.Author, bookFile);
            }
            else
            {
                _mediaFileDeletionService.DeleteTrackFile(bookFile, "Unmapped_Files");
            }
        }

        [HttpDelete("bulk")]
        public object DeleteTrackFiles([FromBody] BookFileListResource resource)
        {
            using var calibreLibraryUse = CalibreLibraryLock.Shared.BeginUse();
            var bookFiles = _mediaFileService.Get(resource.BookFileIds);

            foreach (var bookFile in bookFiles)
            {
                if (bookFile.EditionId > 0 && bookFile.Author != null)
                {
                    _mediaFileDeletionService.DeleteTrackFile(bookFile.Author, bookFile);
                }
                else
                {
                    _mediaFileDeletionService.DeleteTrackFile(bookFile, "Unmapped_Files");
                }
            }

            return new { };
        }

	        [NonAction]
	        public void Handle(BookFileAddedEvent message)
	        {
	            if (IsImportActive())
	            {
	                return;
	            }

	            try
	            {
	                TryBroadcastForFile(message.BookFile);
            }
            catch (Exception ex)
            {
                // Log the error with full details to help diagnose
                _logger.Error(ex, "BookFileController failed processing BookFileAddedEvent - BookFile ID: {0}, Path: {1}, EditionId: {2}", message.BookFile?.Id, message.BookFile?.Path, message.BookFile?.EditionId);

                _logger.Error("Additional details - Author is null: {0}, Edition is null: {1}",
                    message.BookFile?.Author == null,
                    message.BookFile?.Edition == null);

                // Re-throw to maintain existing behavior
                throw;
            }
        }

	        [NonAction]
	        public void Handle(BookFileDeletedEvent message)
	        {
	            if (IsImportActive())
	            {
	                return;
	            }

	            BroadcastResourceChange(ModelAction.Deleted, MapToResource(message.BookFile));
	        }

            [NonAction]
            public void Handle(BookFileUpdatedEvent message)
            {
                try
                {
                    BroadcastUpdated(message.BookFile);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "BookFileController failed processing BookFileUpdatedEvent - BookFile ID: {0}, Path: {1}", message.BookFile?.Id, message.BookFile?.Path);
                    throw;
                }
            }

	        [NonAction]
	        public void Handle(BookFilesAddedEvent message)
	        {
	            if (IsImportActive())
	            {
	                return;
	            }

	            if (message?.BookFiles == null || message.BookFiles.Count == 0)
	            {
	                return;
	            }

            // Choose a representative file for this author group; broadcast only if author changed
            // Prefer a file that already has Author populated.
            var candidate = message.BookFiles.FirstOrDefault(f => f?.Author != null) ?? message.BookFiles.First();
            try
            {
                TryBroadcastForFile(candidate);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "BookFileController failed processing BookFilesAddedEvent (batch) - Candidate BookFile ID: {0}, Path: {1}, EditionId: {2}", candidate?.Id, candidate?.Path, candidate?.EditionId);
            }
        }

        [NonAction]
        public void Handle(ImportSummaryEvent message)
        {
            // Reset between import sessions
            lock (_authorBroadcastLock)
            {
                _lastBroadcastAuthorId = null;
            }
            _logger.Debug("[UI-BROADCAST] Reset last author after ImportSummaryEvent for folder: {0}", message.FolderPath);
        }

	        [NonAction]
	        public void Handle(ImportStageProgressEvent message)
	        {
	            if (message.CommandId.HasValue)
	            {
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
	            }

	            if (message.Stage == ImportStage.ImportComplete)
	            {
	                lock (_authorBroadcastLock)
	                {
	                    _lastBroadcastAuthorId = null;
	                }
	                BroadcastResourceChange(ModelAction.Sync);
		                _logger.Debug("[UI-BROADCAST] Reset last author on ImportComplete stage");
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
	                lock (_authorBroadcastLock)
	                {
	                    _lastBroadcastAuthorId = null;
	                }

	                BroadcastResourceChange(ModelAction.Sync);
	                _logger.Debug("[UI-BROADCAST] Reset last author when import command {0} completed", commandId);
	            }
	        }
	    }
	}
