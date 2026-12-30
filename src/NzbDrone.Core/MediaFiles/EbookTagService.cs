using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO.Abstractions;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Http;
using NzbDrone.Core.MediaFiles.Azw;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.TagExtraction;
using NzbDrone.Core.RootFolders;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.Advanced;
using PdfSharpCore.Pdf.IO;
using VersOne.Epub;

namespace NzbDrone.Core.MediaFiles
{
    public interface IEBookTagService
    {
        Dictionary<string, List<string>> ReadAllTags(IFileInfo file); // Field-agnostic tag reading (multi-value)
        void WriteTags(BookFile trackfile, bool newDownload, bool force = false);
        void SyncTags(List<Edition> books);
        List<RetagBookFilePreview> GetRetagPreviewsByAuthor(int authorId);
        List<RetagBookFilePreview> GetRetagPreviewsByBook(int bookId);
        TagBatch RetagFiles(RetagFilesCommand message, List<BookFile> files, TagBatch batch);
        TagBatch RetagAuthor(RetagAuthorCommand message, IReadOnlyList<Author> authors, TagBatch batch);
    }

    public class EBookTagService : IEBookTagService
    {
        private readonly IMediaFileService _mediaFileService;
        private readonly IRootFolderService _rootFolderService;
        private readonly IConfigService _configService;
        private readonly ICalibreProxy _calibre;
        private readonly ICalibreLibraryGate _libraryGate;
        private readonly Logger _logger;

        public EBookTagService(IMediaFileService mediaFileService,
            IRootFolderService rootFolderService,
            IConfigService configService,
            ICalibreProxy calibre,
            ICalibreLibraryGate libraryGate,
            Logger logger)
        {
            _mediaFileService = mediaFileService;
            _rootFolderService = rootFolderService;
            _configService = configService;
            _calibre = calibre;
            _libraryGate = libraryGate;
            _logger = logger;
        }

        public Dictionary<string, List<string>> ReadAllTags(IFileInfo file)
        {
            var tags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                switch (file.Extension.ToLowerInvariant())
                {
                    case ".epub":
                    case ".kepub":
                        EpubReader.ReadTags(file.FullName, tags);
                        break;
                    case ".azw3":
                    case ".azw":
                    case ".mobi":
                        Azw3File.ReadTags(file.FullName, tags);
                        break;
                    case ".pdf":
                        ReadPdf(file.FullName, tags);
                        break;
                }

                return tags;
            }
            catch (Exception ex) when (IsTagReadFailure(ex))
            {
                throw new TagExtractionException(file.FullName, ex);
            }
        }

        /// <summary>
        /// True when a tag reader failure means the file could not be read. Cancellation and
        /// out-of-memory are not problems with the file, so they propagate unchanged.
        /// </summary>
        internal static bool IsTagReadFailure(Exception ex)
        {
            return ex is not OperationCanceledException and not OutOfMemoryException;
        }

        private void ReadPdf(string file, Dictionary<string, List<string>> tags)
        {
            using var book = PdfReader.Open(file, PdfDocumentOpenMode.InformationOnly);
            foreach (var key in book.Info.Elements.Keys)
            {
                var item = book.Info.Elements[key];
                if (item is PdfReference reference) item = reference.Value;
                var value = item switch
                {
                    PdfString text => text.Value,
                    PdfStringObject text => text.Value,
                    _ => null
                };
                var name = key.TrimStart('/');
                tags.AddTag(name == "Subject" ? "PDF:subject" : name, value);
                if (name == "Author") tags.AddTag("authors", value);
            }

            // XMP is optional. A malformed packet must not erase the independent Info fields.
            try
            {
                var stream = book.Internals.Catalog.Elements.GetDictionary("/Metadata")?.Stream;
                if (stream == null) return;
                using var input = new System.IO.MemoryStream(stream.UnfilteredValue);
                using var reader = XmlReader.Create(input, new XmlReaderSettings { XmlResolver = null, DtdProcessing = DtdProcessing.Prohibit });
                var document = XDocument.Load(reader);
                XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
                foreach (var description in document.Descendants(rdf + "Description"))
                {
                    foreach (var attribute in description.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.Namespace != rdf))
                        tags.AddTag(Field(attribute.Name), attribute.Value);
                    foreach (var field in description.Elements())
                    {
                        foreach (var text in field.DescendantsAndSelf().Where(e => !e.HasElements))
                            tags.AddTag(Field(text.Name == rdf + "li" ? field.Name : text.Name), text.Value);
                    }

                    string Field(XName name)
                    {
                        // Dublin Core is identified by its namespace, regardless of the document's prefix.
                        var prefix = name.NamespaceName == "http://purl.org/dc/elements/1.1/"
                            ? "dc" : description.GetPrefixOfNamespace(name.Namespace) ?? name.NamespaceName;
                        return $"XMP:{prefix}:{name.LocalName}";
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Unable to read optional XMP metadata for '{0}'", file);
            }
        }

        public void WriteTags(BookFile bookFile, bool newDownload, bool force = false)
        {
            if (!force)
            {
                if (_configService.WriteBookTags == WriteBookTagsType.NewFiles && !newDownload)
                {
                    return;
                }
            }

            _logger.Debug($"Writing tags for {bookFile}");

            WriteAutomaticTags(new List<BookFile> { bookFile });
        }

        public void SyncTags(List<Edition> editions)
        {
            if (_configService.WriteBookTags != WriteBookTagsType.Sync)
            {
                return;
            }

            var hydratedEditions = _mediaFileService.HydrateEditionBookFiles(editions);

            var files = new List<BookFile>();
            foreach (var edition in hydratedEditions)
            {
                foreach (var file in edition.BookFiles ?? new List<BookFile>())
                {
                    file.Edition = edition;
                    files.Add(file);
                }
            }

            WriteAutomaticTags(files);
        }

        private void WriteAutomaticTags(List<BookFile> files)
        {
            files = files.Where(file => file.CalibreId != 0).ToList();
            if (files.Count == 0)
            {
                return;
            }

            var batch = new TagBatch();
            List<RootFolder> roots = null;
            try
            {
                RetagBatch(files, _configService.UpdateCovers, _configService.EmbedMetadata, batch, ref roots);
            }
            finally
            {
                batch.Timer.Stop();
                LogBatch(batch);
            }
        }

        private void LogBatch(TagBatch batch)
        {
            var missingBooks = batch.MissingCalibreBooks.Values.Sum();
            var invalidSettings = batch.InvalidCalibreSettings.Values.Sum();
            if (!batch.HasProblems) return;
            _logger.Warn("Calibre tags: {0} written, {1} failed, {2} incomplete, {3} not attempted (connection or server error, access refusal, rate limit, or unusable Calibre response), " +
                "{4} symlinks skipped, {5} not registered, {6} missing Calibre books, {7} missing roots, {8} roots not linked, " +
                "{9} invalid settings, {10} pages/{11} ids read in {12} ms",
                batch.Written, batch.Failed, batch.Incomplete, batch.Unavailable, batch.SkippedSymlinks,
                batch.NotInCalibre, missingBooks, batch.MissingRootFolder, batch.RootNotLinkedToCalibre, invalidSettings,
                batch.CalibrePages, batch.CalibreIds, batch.Timer.ElapsedMilliseconds);
        }

        public List<RetagBookFilePreview> GetRetagPreviewsByAuthor(int authorId)
        {
            var files = RetagMediaScope.Select(_mediaFileService.GetFilesByAuthor(authorId), BookMediaType.Ebook).ToList();

            return GetPreviews(files).ToList();
        }

        public List<RetagBookFilePreview> GetRetagPreviewsByBook(int bookId)
        {
            var files = RetagMediaScope.Select(_mediaFileService.GetFilesByBook(bookId), BookMediaType.Ebook).ToList();

            return GetPreviews(files).ToList();
        }

        public TagBatch RetagFiles(RetagFilesCommand message, List<BookFile> files, TagBatch batch)
        {
            files = RetagMediaScope.Select(files, BookMediaType.Ebook, batch).ToList();
            List<RootFolder> roots = null;
            RetagBatch(files, message.UpdateCovers, message.EmbedMetadata, batch, ref roots);
            return batch;
        }

        public TagBatch RetagAuthor(RetagAuthorCommand message, IReadOnlyList<Author> authors, TagBatch batch)
        {
            List<RootFolder> roots = null;
            RetagMediaScope.ForEachAuthor(authors, _mediaFileService, BookMediaType.Ebook, batch, files =>
            {
                _logger.ProgressInfo("Re-tagging ebook files for {0}", batch.CurrentAuthor);
                RetagBatch(files, message.UpdateCovers, message.EmbedMetadata, batch, ref roots);
            });

            return batch;
        }

        private void RetagBatch(List<BookFile> files, bool updateCovers, bool embedMetadata, TagBatch batch, ref List<RootFolder> roots)
        {
            if (files.Count == 0)
            {
                return;
            }

            roots ??= _rootFolderService.All();
            ReadCalibrePages(files, roots, batch, (file, reason, library, rootPath, retryAfter) =>
            {
                switch (reason)
                {
                    case RetagSkipReason.NotInCalibre:
                        batch.NotInCalibre++;
                        break;
                    case RetagSkipReason.MissingRootFolder:
                        batch.MissingRootFolder++;
                        break;
                    case RetagSkipReason.RootNotLinkedToCalibre:
                        batch.RootNotLinkedToCalibre++;
                        break;
                    case RetagSkipReason.InvalidCalibreSettings:
                        batch.InvalidCalibreSettings.TryGetValue(rootPath, out var count);
                        batch.InvalidCalibreSettings[rootPath] = count + 1;
                        break;
                    case RetagSkipReason.MissingCalibreBook:
                        batch.MissingCalibreBooks.TryGetValue(library, out var missing);
                        batch.MissingCalibreBooks[library] = missing + 1;
                        break;
                    case RetagSkipReason.LibraryUnavailable:
                        batch.SkipUnavailable(library, retryAfter, _libraryGate.GetFailureContext(library));
                        break;
                    default:
                        batch.Failed++;
                        break;
                }
            }, (page, root, key, _) =>
            {
                foreach (var file in page)
                {
                    if (!_libraryGate.TryBegin(key, out var retryAfter))
                    {
                        batch.SkipUnavailable(key, retryAfter, _libraryGate.GetFailureContext(key));
                        continue;
                    }

                    try
                    {
                        var result = _calibre.SetFields(file, root.CalibreSettings, updateCovers, embedMetadata, path => batch.SkippedSymlinkPaths.Add(path));
                        _libraryGate.ReportSuccess(key);
                        if (result == CalibreTagUpdateResult.Completed)
                        {
                            batch.Written++;
                        }
                        // Skipped is a protected symlink, already counted by SkippedSymlinkPaths.
                        else if (result == CalibreTagUpdateResult.Incomplete)
                        {
                            CountIncomplete(batch, embedMetadata);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        _libraryGate.ReportInconclusive(key);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        var accepted = ex is CalibreException { WriteAccepted: true };
                        var protectedSkip = accepted && ex is not CalibreException { FormatPreparationFailed: true } &&
                            batch.SkippedSymlinkPaths.Contains(file.Path);
                        _logger.Debug(ex, "Calibre write failed for {0}", file.Path);
                        var outcome = _libraryGate.ReportException(key, ex, file.Path);
                        if (protectedSkip)
                        {
                            // A protected file remains skipped unless a sibling had a known preparation failure.
                        }
                        else if (accepted)
                        {
                            CountIncomplete(batch, embedMetadata);
                        }
                        else if (outcome is HttpServiceResult.RateLimited or HttpServiceResult.ConnectionFailure)
                        {
                            _libraryGate.CanBegin(key, out retryAfter);
                            batch.SkipUnavailable(key, retryAfter, file.Path);
                        }
                        else if (outcome == HttpServiceResult.Outage)
                        {
                            batch.Unconfirmed++;
                        }
                        else
                        {
                            batch.Failed++;
                        }

                        if (!HttpServiceHealth.OpensBackoff(outcome))
                        {
                            if (protectedSkip)
                            {
                                _logger.Warn("Calibre metadata follow-up failed for protected symlink {0}: {1}", file.Path,
                                    CalibreLibraryGate.GetFailureReason(ex));
                            }
                            else
                            {
                                _logger.Error(ex, "Unable to finish writing ebook tags for {0}; continuing batch", file.Path);
                            }
                        }
                    }
                }
            }, writeOnPageFailure: true);
        }

        private static void CountIncomplete(TagBatch batch, bool embedMetadata)
        {
            if (embedMetadata)
            {
                batch.CalibreIncomplete++;
            }
            else
            {
                batch.CalibreDetailsIncomplete++;
            }
        }

        // Preview and Retag share root resolution, library isolation and bounded existence reads.
        // Consume a good page before fetching the next, so a later outage cannot discard its work.
        private void ReadCalibrePages(List<BookFile> files, List<RootFolder> roots, TagBatch batch,
            Action<BookFile, RetagSkipReason, string, string, TimeSpan> skip,
            Action<List<BookFile>, RootFolder, string, Dictionary<int, CalibreBook>> consume, bool writeOnPageFailure = false)
        {
            var groups = new Dictionary<string, (RootFolder Root, List<BookFile> Files)>();
            foreach (var file in files)
            {
                if (file.CalibreId == 0)
                {
                    skip(file, RetagSkipReason.NotInCalibre, null, null, TimeSpan.Zero);
                    continue;
                }

                var root = _rootFolderService.GetBestRootFolder(file.Path, roots);
                if (root == null)
                {
                    skip(file, RetagSkipReason.MissingRootFolder, null, null, TimeSpan.Zero);
                    continue;
                }

                var key = _libraryGate.GetKey(root.CalibreSettings);
                if (key == null)
                {
                    skip(file, root.CalibreSettings == null ? RetagSkipReason.RootNotLinkedToCalibre : RetagSkipReason.InvalidCalibreSettings,
                        null, root.Path, TimeSpan.Zero);
                    continue;
                }

                // Root-folder validation rejects duplicate library keys, so one library
                // has one set of credentials/output settings even though those are not in the key.
                if (!groups.TryGetValue(key, out var group))
                {
                    group = (root, new List<BookFile>());
                    groups.Add(key, group);
                }

                group.Files.Add(file);
            }

            foreach (var (key, group) in groups)
            {
                var pages = group.Files.GroupBy(file => file.CalibreId).Chunk(CalibreProxy.PageSize).ToList();
                for (var pageIndex = 0; pageIndex < pages.Count; pageIndex++)
                {
                    var page = pages[pageIndex];
                    var pageFiles = page.SelectMany(filesForId => filesForId).ToList();
                    if (!_libraryGate.TryBegin(key, out var retryAfter))
                    {
                        foreach (var file in pageFiles)
                        {
                            skip(file, RetagSkipReason.LibraryUnavailable, key, null, retryAfter);
                        }

                        continue;
                    }

                    Dictionary<int, CalibreBook> books;
                    var pageTimer = Stopwatch.StartNew();
                    var pageRead = false;
                    try
                    {
                        books = _calibre.GetBooks(page.Select(filesForId => filesForId.Key).ToList(), group.Root.CalibreSettings)
                            .ToDictionary(book => book.Id);
                        _libraryGate.ReportSuccess(key);
                        pageRead = true;
                        batch.CalibrePages++;
                        batch.CalibreIds += page.Length;
                    }
                    catch (OperationCanceledException)
                    {
                        _libraryGate.ReportInconclusive(key);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        pageTimer.Stop();
                        _logger.Debug(ex, "Calibre page read failed for {0}", key);
                        var outcome = _libraryGate.ReportException(key, ex, libraryRequest: true);
                        var unavailable = HttpServiceHealth.OpensBackoff(outcome);
                        if (unavailable)
                        {
                            _libraryGate.CanBegin(key, out retryAfter);
                        }
                        else
                        {
                            var cause = CalibreLibraryGate.Unwrap(ex);
                            _logger.Warn("Unable to read a page from Calibre {0}: {1}; continuing other work", key,
                                CalibreLibraryGate.GetFailureReason(ex, libraryRequest: true));
                            if (writeOnPageFailure && HttpTransportErrors.GetStatusCode(exception: cause) == System.Net.HttpStatusCode.InternalServerError)
                            {
                                consume(pageFiles, group.Root, key, null);
                                continue;
                            }
                        }

                        foreach (var file in pageFiles)
                        {
                            skip(file, unavailable ? RetagSkipReason.LibraryUnavailable : RetagSkipReason.LibraryPreviewFailed, key, null, retryAfter);
                        }

                        continue;
                    }
                    finally
                    {
                        _logger.Debug("Calibre {0}: {1} {2} ids in {3} ms (page {4}/{5})", key, pageRead ? "read" : "failed",
                            page.Length, pageTimer.ElapsedMilliseconds, pageIndex + 1, pages.Count);
                    }

                    foreach (var file in pageFiles.Where(file => !books.ContainsKey(file.CalibreId)))
                    {
                        skip(file, RetagSkipReason.MissingCalibreBook, key, null, TimeSpan.Zero);
                    }

                    consume(pageFiles.Where(file => books.ContainsKey(file.CalibreId)).ToList(), group.Root, key, books);
                }
            }
        }

        private List<RetagBookFilePreview> GetPreviews(List<BookFile> files)
        {
            var previews = new List<RetagBookFilePreview>();
            if (files.Count == 0)
            {
                return previews;
            }

            var batch = new TagBatch();
            ReadCalibrePages(files, _rootFolderService.All(), batch,
                (file, reason, library, rootPath, retryAfter) => previews.Add(SkippedPreview(file, reason, library,
                    reason == RetagSkipReason.LibraryUnavailable ? DateTime.UtcNow.Add(retryAfter) : null, rootPath)),
                (page, root, key, books) =>
                {
                    foreach (var file in page)
                    {
                        try
                        {
                            var preview = BuildPreview(file, books[file.CalibreId], root.CalibreSettings);
                            if (preview.Changes.Count > 0)
                            {
                                previews.Add(preview);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn(ex, "Unable to build Calibre tag preview for {0}", file.Path);
                            previews.Add(SkippedPreview(file, RetagSkipReason.LibraryPreviewFailed, key));
                        }
                    }
                });
            return previews;
        }

        private static RetagBookFilePreview SkippedPreview(BookFile file, RetagSkipReason reason, string library = null, DateTime? retryAfter = null, string rootPath = null)
        {
            return new RetagBookFilePreview
            {
                AuthorId = file.Author?.Id ?? 0,
                BookId = file.Edition?.BookId ?? 0,
                BookFileId = file.Id,
                Title = file.Edition?.Title,
                Path = file.Path,
                IsCalibreFormat = true,
                SkipReason = reason,
                CalibreLibrary = library,
                RetryAfter = retryAfter,
                RetryNow = retryAfter <= DateTime.UtcNow,
                RootFolderPath = rootPath
            };
        }

        private RetagBookFilePreview BuildPreview(BookFile file, CalibreBook oldTags, CalibreSettings settings)
        {
            var edition = file.Edition;
            var book = edition.Book;
            var serieslink = BookSeries.Select(book);

            var series = serieslink?.Series.Value;
            double? seriesIndex = null;
            if (double.TryParse(serieslink?.Position, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
            {
                _logger.Trace($"Parsed {serieslink?.Position} as {index}");
                seriesIndex = index;
            }

            var textInfo = CultureInfo.InvariantCulture.TextInfo;
            var genres = (book.Genres ?? new List<string>()).Where(x => x.IsNotNullOrWhiteSpace()).Select(x => textInfo.ToTitleCase(x.Replace('-', ' '))).ToList();

            var newTags = new CalibreBook
            {
                Title = edition.Title,
                Authors = new List<string> { file.Author.Name },
                PubDate = book.ReleaseDate,
                Publisher = edition.Publisher,
                Languages = new List<string> { edition.Language.CanonicalizeLanguage() },
                Tags = genres,
                Comments = edition.Overview,
                Rating = (int)((edition.Ratings?.Value ?? 0) * 2) / 2.0,
                Identifiers = new Dictionary<string, string>
                {
                    { "isbn", BookEditionIdentity.GetTagIsbn(edition) },
                    { "asin", edition.Asin },
                    { "goodreads", edition.ForeignEditionId }
                },
                Series = series?.Title,
                Position = seriesIndex
            };

            // Tags are not rewritten for libraries that only set them when the book is added.
            if (settings?.SetTagsOnAddOnly == true)
            {
                newTags.Tags = oldTags.Tags;
            }

            return new RetagBookFilePreview
            {
                AuthorId = file.Author.Id,
                BookId = file.Edition.BookId,
                BookFileId = file.Id,
                Title = edition.Title,
                Path = file.Path,
                IsFileSymlink = FileMutationSafetyService.IsFileSymlink(file.Path),
                IsCalibreFormat = true,
                Changes = oldTags.Diff(newTags)
            };
        }
    }
}
