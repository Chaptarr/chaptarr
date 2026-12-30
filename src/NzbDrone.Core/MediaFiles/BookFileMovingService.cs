using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using NLog;
using NzbDrone.Common;
using NzbDrone.Common.Disk;
using NzbDrone.Common.EnsureThat;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles.BookImport;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.MediaFiles
{
    public interface IMoveBookFiles
    {
        BookFileMovePlan GetOrganizeDestination(BookFile bookFile, Author author, bool moveToCanonicalAuthorFolder, RenameBatchContext renameBatchContext = null);
        BookFile MoveBookFile(BookFile bookFile, Author author, BookFileMovePlan plan, RenameBatchContext renameBatchContext = null);
        BookFile MoveBookFile(BookFile bookFile, LocalBook localBook);
        BookFile CopyBookFile(BookFile bookFile, LocalBook localBook);
        string GetImportDestinationPath(BookFile bookFile, LocalBook localBook);
        bool CompleteImportReplicas(BookFile bookFile, LocalBook localBook);
        void RemoveReplacedCalibreFormat(BookFile replacedFile, BookFile newFile);
        bool RollbackCalibreImport(LocalBook localBook);
        void CompleteCalibreImport(LocalBook localBook);
        string RestoreCalibreFormat(BookFile file, string backupPath);
    }

    public sealed class BookFileMovePlan
    {
        public bool CanOrganize { get; set; }
        public string SkipReason { get; set; }
        public string SourceAuthorFolderPath { get; set; }
        public string DestinationAuthorFolderPath { get; set; }
        public string DestinationPath { get; set; }
        public List<string> ReplicaPaths { get; set; }
        public bool ShouldUpdateStoredAuthorPath { get; set; }

        public static BookFileMovePlan Skipped(string reason)
        {
            return new BookFileMovePlan
            {
                CanOrganize = false,
                SkipReason = reason
            };
        }
    }

    public class BookFileMovingService : IMoveBookFiles
    {
        private readonly IEditionService _editionService;
        private readonly IUpdateBookFileService _updateBookFileService;
        private readonly IBuildFileNames _buildFileNames;
        private readonly IBuildAuthorPaths _authorPathBuilder;
        private readonly INamingConfigService _namingConfigService;
        private readonly IEbookColocationPlanner _ebookColocationPlanner;
        private readonly IDiskTransferService _diskTransferService;
        private readonly IDiskProvider _diskProvider;
        private readonly IRecycleBinProvider _recycleBinProvider;
        private readonly IRootFolderWatchingService _rootFolderWatchingService;
        private readonly IMediaFileAttributeService _mediaFileAttributeService;
        private readonly IEventAggregator _eventAggregator;
        private readonly IConfigService _configService;
        private readonly IRootFolderService _rootFolderService;
        private readonly ICalibreProxy _calibre;
        private readonly Logger _logger;

        public BookFileMovingService(IEditionService editionService,
                                      IUpdateBookFileService updateBookFileService,
                                      IBuildFileNames buildFileNames,
                                      IBuildAuthorPaths authorPathBuilder,
                                      INamingConfigService namingConfigService,
                                      IEbookColocationPlanner ebookColocationPlanner,
                                      IDiskTransferService diskTransferService,
                                      IDiskProvider diskProvider,
                                      IRecycleBinProvider recycleBinProvider,
                                      IRootFolderWatchingService rootFolderWatchingService,
                                      IMediaFileAttributeService mediaFileAttributeService,
                                      IEventAggregator eventAggregator,
                                      IConfigService configService,
                                      Logger logger,
                                      IRootFolderService rootFolderService,
                                      ICalibreProxy calibre)
        {
            _rootFolderService = rootFolderService;
            _calibre = calibre;
            _editionService = editionService;
            _updateBookFileService = updateBookFileService;
            _buildFileNames = buildFileNames;
            _authorPathBuilder = authorPathBuilder;
            _namingConfigService = namingConfigService;
            _ebookColocationPlanner = ebookColocationPlanner;
            _diskTransferService = diskTransferService;
            _diskProvider = diskProvider;
            _recycleBinProvider = recycleBinProvider;
            _rootFolderWatchingService = rootFolderWatchingService;
            _mediaFileAttributeService = mediaFileAttributeService;
            _eventAggregator = eventAggregator;
            _configService = configService;
            _logger = logger;
        }

        public BookFileMovePlan GetOrganizeDestination(BookFile bookFile, Author author, bool moveToCanonicalAuthorFolder, RenameBatchContext renameBatchContext = null)
        {
            if (bookFile == null || author == null)
            {
                return BookFileMovePlan.Skipped("The file or author is unavailable.");
            }

            if (bookFile.Path.IsNullOrWhiteSpace())
            {
                return BookFileMovePlan.Skipped("The tracked file has no source path.");
            }

            var edition = GetEditionWithBookContext(bookFile);
            if (edition?.Book == null)
            {
                return BookFileMovePlan.Skipped($"Edition {bookFile.EditionId} is missing its book information.");
            }

            if (bookFile.Quality?.Quality == null)
            {
                return BookFileMovePlan.Skipped("The file has no media quality, so its media root cannot be determined.");
            }

            var rootFolderPath = author.GetRootFolderForQuality(bookFile.Quality.Quality);
            if (rootFolderPath.IsNullOrWhiteSpace())
            {
                return BookFileMovePlan.Skipped("No root folder is configured for this media type.");
            }

            // Calibre owns the layout of its library; never move its files on disk.
            if (bookFile.CalibreId > 0 || GetCalibreRootFolder(author, bookFile) != null)
            {
                return BookFileMovePlan.Skipped("Files in a Calibre library are organized by Calibre.");
            }

            // The configured root chooses the destination; a tracked source may live elsewhere.
            // Without a known source author folder, leave its empty-folder cleanup alone.
            if (!TryGetPhysicalAuthorFolder(rootFolderPath, bookFile.Path, out var sourceAuthorFolderPath) &&
                !moveToCanonicalAuthorFolder)
            {
                return BookFileMovePlan.Skipped("The file's current author folder cannot be determined from its configured root.");
            }

            var mediaType = GetEffectiveMediaType(bookFile);
            var namingConfig = _namingConfigService.GetConfig();
            var destinationAuthorFolderPath = sourceAuthorFolderPath;
            if (moveToCanonicalAuthorFolder)
            {
                var canonicalFolderName = _buildFileNames.GetAuthorFolder(author, namingConfig, mediaType);
                if (canonicalFolderName.IsNullOrWhiteSpace())
                {
                    return BookFileMovePlan.Skipped("The canonical author folder name could not be calculated.");
                }

                destinationAuthorFolderPath = Path.Combine(rootFolderPath, canonicalFolderName);
            }

            var newFileName = _buildFileNames.BuildBookFileName(author, edition, bookFile, namingConfig);
            var extension = Path.GetExtension(bookFile.Path);
            var fileNameOnly = Path.GetFileName(newFileName) + extension;
            var destinationPath = Path.Combine(destinationAuthorFolderPath, newFileName + extension);
            var colocationPlan = _ebookColocationPlanner.Plan(bookFile, author, edition, fileNameOnly, renameBatchContext);

            if (colocationPlan.Applies)
            {
                destinationPath = colocationPlan.PrimaryPath;
                if (!TryGetPhysicalAuthorFolder(rootFolderPath, destinationPath, out destinationAuthorFolderPath))
                {
                    return BookFileMovePlan.Skipped("The colocated destination author folder cannot be determined from its configured root.");
                }
            }

            return new BookFileMovePlan
            {
                CanOrganize = true,
                SourceAuthorFolderPath = sourceAuthorFolderPath,
                DestinationAuthorFolderPath = destinationAuthorFolderPath,
                DestinationPath = destinationPath,
                ReplicaPaths = colocationPlan.Applies ? colocationPlan.ReplicaPaths : null,
                ShouldUpdateStoredAuthorPath = moveToCanonicalAuthorFolder && !colocationPlan.Applies
            };
        }

        public BookFile MoveBookFile(BookFile bookFile, Author author, BookFileMovePlan plan, RenameBatchContext renameBatchContext = null)
        {
            var edition = GetEditionWithBookContext(bookFile);
            if (edition?.Book == null)
            {
                throw new InvalidOperationException($"Unable to move book file '{bookFile?.Path}' because edition '{bookFile?.EditionId}' is missing book context.");
            }

            bookFile.Edition ??= edition;
            if (!plan.CanOrganize)
            {
                throw new InvalidOperationException(plan.SkipReason);
            }

            EnsureBookFolder(bookFile, author, edition.Book, plan.DestinationPath, plan.DestinationAuthorFolderPath);
            _logger.Debug("Organizing book file: {0} to {1}", bookFile, plan.DestinationPath);

            var ownCopy = bookFile.Path.PathNotEquals(plan.DestinationPath) &&
                bookFile.ReplicaPaths?.Contains(plan.DestinationPath, PathEqualityComparer.Instance) == true &&
                _diskProvider.FileExists(plan.DestinationPath);
            if (ownCopy)
            {
                // Organize may choose a managed copy as the primary. Verify it without
                // deleting either file; the former primary becomes a tracked copy.
                if (!_diskProvider.FilesEqual(bookFile.Path, plan.DestinationPath))
                {
                    throw new FileAlreadyExistsException("The destination is this ebook's managed copy, but its contents differ from the primary. Both files were kept.", plan.DestinationPath);
                }
                bookFile.ReplicaPaths = bookFile.ReplicaPaths.Where(path => path.PathNotEquals(plan.DestinationPath))
                    .Append(bookFile.Path).Distinct(PathEqualityComparer.Instance).ToList();
                bookFile.Path = plan.DestinationPath;
            }
            else if (plan.ReplicaPaths == null || bookFile.Path.PathNotEquals(plan.DestinationPath))
            {
                TransferFile(bookFile, author, edition.Book, plan.DestinationPath, TransferMode.Move, plan.DestinationAuthorFolderPath);
            }

            if (plan.ReplicaPaths != null)
            {
                // Organize preserves existing managed copies, including
                // after colocation is disabled; only create missing desired copies.
                var retained = plan.ReplicaPaths.Concat(bookFile.ReplicaPaths ?? new List<string>()).ToList();
                ReconcileReplicaFiles(bookFile, retained, Array.Empty<string>(), preferHardlinks: _configService.CopyUsingHardlinks, refreshExisting: false);
            }

            return bookFile;
        }

        public BookFile MoveBookFile(BookFile bookFile, LocalBook localBook)
        {
            var calibreRoot = GetCalibreRootFolder(localBook.Author, bookFile);
            if (calibreRoot != null)
            {
                return ImportToCalibre(bookFile, localBook, calibreRoot, deleteSource: true);
            }

            var filePath = GetImportDestinationPath(bookFile, localBook, out var replicaPaths);

            if (replicaPaths != null)
            {
                EnsureTrackFolder(bookFile, localBook, filePath);
                _logger.Debug("Colocating ebook file: {0} to {1}", bookFile.Path, filePath);

                if (bookFile.Path.PathNotEquals(filePath))
                {
                    TransferFile(bookFile, localBook.Author, localBook.Book, filePath, TransferMode.Move);
                }

                ReconcileImportReplicas(bookFile, localBook, replicaPaths);
                return bookFile;
            }

            EnsureTrackFolder(bookFile, localBook, filePath);

            _logger.Debug("Moving book file: {0} to {1}", bookFile.Path, filePath);

            return TransferFile(bookFile, localBook.Author, localBook.Book, filePath, TransferMode.Move);
        }

        public BookFile CopyBookFile(BookFile bookFile, LocalBook localBook)
        {
            var calibreRoot = GetCalibreRootFolder(localBook.Author, bookFile);
            if (calibreRoot != null)
            {
                return ImportToCalibre(bookFile, localBook, calibreRoot, deleteSource: false);
            }

            var filePath = GetImportDestinationPath(bookFile, localBook, out var replicaPaths);

            if (replicaPaths != null)
            {
                EnsureTrackFolder(bookFile, localBook, filePath);

                var primaryMode = _configService.CopyUsingHardlinks ? TransferMode.HardLinkOrCopy : TransferMode.Copy;
                if (bookFile.Path.PathNotEquals(filePath))
                {
                    _logger.Debug("{0} ebook file: {1} to {2}", primaryMode.HasFlag(TransferMode.HardLink) ? "Hardlinking" : "Copying", bookFile.Path, filePath);
                    TransferFile(bookFile, localBook.Author, localBook.Book, filePath, primaryMode);
                }
                else
                {
                    _logger.Debug("Ebook file already at destination: {0}", filePath);
                }

                ReconcileImportReplicas(bookFile, localBook, replicaPaths);
                return bookFile;
            }

            EnsureTrackFolder(bookFile, localBook, filePath);

            if (_configService.CopyUsingHardlinks)
            {
                _logger.Debug("Hardlinking book file: {0} to {1}", bookFile.Path, filePath);
                return TransferFile(bookFile, localBook.Author, localBook.Book, filePath, TransferMode.HardLinkOrCopy);
            }

            _logger.Debug("Copying book file: {0} to {1}", bookFile.Path, filePath);
            return TransferFile(bookFile, localBook.Author, localBook.Book, filePath, TransferMode.Copy);
        }

        public string GetImportDestinationPath(BookFile bookFile, LocalBook localBook)
        {
            return GetImportDestinationPath(bookFile, localBook, out _);
        }

        private string GetImportDestinationPath(BookFile bookFile, LocalBook localBook, out List<string> replicaPaths)
        {
            replicaPaths = null;

            var newFileName = _buildFileNames.BuildBookFileName(localBook.Author, localBook.Edition, bookFile);
            var extension = Path.GetExtension(localBook.Path);
            var fileNameOnly = Path.GetFileName(newFileName) + extension;

            var bookPath = _authorPathBuilder.BuildPathForQuality(localBook.Author, bookFile.Quality.Quality, useExistingRelativeFolder: false);
            var filePath = Path.Combine(bookPath, newFileName + extension);

            var colocationPlan = _ebookColocationPlanner.Plan(bookFile, localBook.Author, localBook.Edition, fileNameOnly);
            if (colocationPlan.Applies)
            {
                replicaPaths = colocationPlan.ReplicaPaths;
                return colocationPlan.PrimaryPath;
            }

            if (colocationPlan.ShouldCleanupReplicas)
            {
                localBook.PendingReplicaPaths = new List<string>();
            }

            return filePath;
        }

        private RootFolder GetCalibreRootFolder(Author author, BookFile bookFile)
        {
            if (_rootFolderService == null || _calibre == null || author == null || bookFile?.Quality?.Quality == null)
            {
                return null;
            }

            // Only ebooks go to Calibre; audiobooks always use the normal disk transfer.
            var extension = Path.GetExtension(bookFile.Path);
            if (extension.IsNullOrWhiteSpace() || !MediaFileExtensions.TextExtensions.Contains(extension.ToLowerInvariant()))
            {
                return null;
            }

            var rootFolderPath = author.GetRootFolderForQuality(bookFile.Quality.Quality);
            if (rootFolderPath.IsNullOrWhiteSpace())
            {
                return null;
            }

            var rootFolder = _rootFolderService.GetBestRootFolder(rootFolderPath);
            return rootFolder?.IsCalibreLibrary == true ? rootFolder : null;
        }

        private BookFile ImportToCalibre(BookFile bookFile, LocalBook localBook, RootFolder rootFolder, bool deleteSource)
        {
            if (rootFolder.CalibreSettings == null)
            {
                throw new CalibreException($"Root folder '{rootFolder.Path}' is marked as a Calibre library but has no Calibre connection settings.");
            }

            var sourcePath = bookFile.Path;
            if (!_diskProvider.FileExists(sourcePath))
            {
                throw new FileNotFoundException("Book file path does not exist", sourcePath);
            }

            // A file that already lives inside the library and is known to Calibre needs no upload;
            // uploading it again would create a duplicate Calibre entry.
            if (bookFile.CalibreId > 0 && rootFolder.Path.IsParentPath(sourcePath))
            {
                _logger.Debug("Book file is already in Calibre library {0} as id {1}: {2}", rootFolder.Path, bookFile.CalibreId, sourcePath);
                return bookFile;
            }

            // CalibreProxy.SetFields reads the author, edition and book from the file.
            bookFile.Author ??= localBook.Author;
            bookFile.Edition ??= localBook.Edition;
            if (bookFile.Edition != null && bookFile.Edition.Book == null)
            {
                bookFile.Edition.Book = localBook.Book;
            }

            if (bookFile.Author == null || bookFile.Edition?.Book == null)
            {
                throw new CalibreException($"Cannot add '{sourcePath}' to Calibre because its author or book details are missing.");
            }

            _logger.Info("Adding book file to Calibre library '{0}': {1}", rootFolder.Path, sourcePath);

            var importedFormat = Path.GetExtension(sourcePath).TrimStart('.');
            var originalCalibreId = bookFile.CalibreId;
            var existingBook = originalCalibreId > 0 ? GetExistingCalibreBook(originalCalibreId, rootFolder.CalibreSettings) : null;
            if (existingBook == null)
            {
                bookFile.CalibreId = 0;
            }

            var undo = new CalibreImportUndo
            {
                Settings = rootFolder.CalibreSettings,
                CalibreId = bookFile.CalibreId,
                CreatedBook = existingBook == null,
                SourcePath = sourcePath,
                DeleteSource = deleteSource && !rootFolder.Path.IsParentPath(sourcePath)
            };

            if (!undo.CreatedBook)
            {
                // Only formats this import adds may be removed again.
                var existingFormats = existingBook.Formats ?? new Dictionary<string, CalibreBookFormat>();
                undo.AddedFormats = (rootFolder.CalibreSettings.OutputFormat ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Append(importedFormat)
                    .Where(format => !existingFormats.Keys.Contains(format, StringComparer.OrdinalIgnoreCase))
                    .Select(format => format.ToUpperInvariant())
                    .Distinct()
                    .ToList();

                // Calibre overwrites a format it already has. A tracked one was moved aside by the
                // import; any other needs its own copy to survive a failure.
                var replacedPath = GetFormatPath(existingBook, importedFormat);
                if (replacedPath != null && _diskProvider.FileExists(replacedPath))
                {
                    var backupPath = Path.Combine(rootFolder.Path, $"{Path.GetFileName(replacedPath)}.chaptarr-upgrade~{Guid.NewGuid():N}");
                    _diskProvider.CopyFile(replacedPath, backupPath);
                    undo.ReplacedFormatBackup = backupPath;
                }
            }

            var importingFile = bookFile;
            try
            {
                bookFile = _calibre.AddAndConvert(bookFile, rootFolder.CalibreSettings);
                undo.CalibreId = bookFile.CalibreId;

                // Track the format this import added, at the path Calibre reports for it. SetFields leaves
                // the download path in place when Chaptarr cannot see the stored file.
                var calibreBook = _calibre.GetBook(bookFile.CalibreId, rootFolder.CalibreSettings);
                var importedPath = GetFormatPath(calibreBook, importedFormat);
                if (importedPath != null)
                {
                    bookFile.Path = importedPath;
                }

                if (bookFile.Path.PathEquals(sourcePath))
                {
                    throw new CalibreException($"Calibre accepted '{sourcePath}' but did not report where it stored the file. Check the remote path mapping for the Calibre host.");
                }

                if (!_diskProvider.FileExists(bookFile.Path))
                {
                    throw new CalibreException($"Calibre stored the book at '{bookFile.Path}', but Chaptarr cannot see that file. Check the Calibre root folder path and remote path mappings.");
                }

                bookFile.Size = _diskProvider.GetFileSize(bookFile.Path);
            }
            catch
            {
                // AddAndConvert sets the Calibre id on the file before later steps can fail.
                undo.CalibreId = importingFile.CalibreId;
                importingFile.CalibreId = originalCalibreId;
                importingFile.Path = sourcePath;
                UndoCalibreImport(undo);
                throw;
            }

            localBook.CalibreImport = undo;
            return bookFile;
        }

        // Null when the book was deleted in Calibre, so an import can add it again instead of failing.
        private CalibreBook GetExistingCalibreBook(int calibreId, CalibreSettings settings)
        {
            try
            {
                return _calibre.GetBook(calibreId, settings);
            }
            catch (CalibreException ex) when (HttpTransportErrors.GetStatusCode(exception: CalibreLibraryGate.Unwrap(ex)) == HttpStatusCode.NotFound)
            {
                _logger.Debug("Calibre no longer has book {0}", calibreId);
                return null;
            }
        }

        private static string GetFormatPath(CalibreBook book, string format)
        {
            var path = book?.Formats?.FirstOrDefault(x => x.Key.Equals(format, StringComparison.OrdinalIgnoreCase)).Value?.Path;
            return path.IsNullOrWhiteSpace() ? null : path;
        }

        // Puts back a file whose folder Calibre renamed during a failed upgrade. Returns its new path.
        public string RestoreCalibreFormat(BookFile file, string backupPath)
        {
            var rootFolder = _rootFolderService.GetBestRootFolder(file.Path);
            if (rootFolder?.IsCalibreLibrary != true || rootFolder.CalibreSettings == null)
            {
                throw new CalibreException($"'{file.Path}' is not in a Calibre library");
            }

            _calibre.AddFormat(file, rootFolder.CalibreSettings, backupPath);
            var path = GetFormatPath(_calibre.GetBook(file.CalibreId, rootFolder.CalibreSettings), Path.GetExtension(file.Path).TrimStart('.'));
            _diskProvider.DeleteFile(backupPath);
            return path;
        }

        // Undoes a Calibre import whose database commit failed, so a retry starts clean
        // instead of adding a duplicate book to Calibre.
        public bool RollbackCalibreImport(LocalBook localBook)
        {
            var undo = localBook?.CalibreImport;
            if (undo == null)
            {
                return false;
            }

            localBook.CalibreImport = null;
            _logger.Warn("Import failed after the book was added to Calibre; undoing the Calibre import of {0}", undo.SourcePath);
            UndoCalibreImport(undo);
            return true;
        }

        private void UndoCalibreImport(CalibreImportUndo undo)
        {
            if (undo.CalibreId <= 0)
            {
                return;
            }

            try
            {
                if (undo.CreatedBook)
                {
                    _logger.Info("Removing Calibre book {0} added by the failed import", undo.CalibreId);
                    _calibre.DeleteBook(new BookFile { CalibreId = undo.CalibreId }, undo.Settings);
                }
                else
                {
                    if (undo.AddedFormats.Any())
                    {
                        _logger.Info("Removing {0} added to Calibre book {1} by the failed import", string.Join(", ", undo.AddedFormats), undo.CalibreId);
                        _calibre.RemoveFormats(undo.CalibreId, undo.AddedFormats, undo.Settings);
                    }

                    if (undo.ReplacedFormatBackup != null)
                    {
                        // The import replaced a file of its own format.
                        _calibre.AddFormat(new BookFile { CalibreId = undo.CalibreId, Path = undo.SourcePath }, undo.Settings, undo.ReplacedFormatBackup);
                        DeleteReplacedFormatBackup(undo);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Could not undo the Calibre import for book {0}; check it in Calibre before retrying.{1}", undo.CalibreId,
                    undo.ReplacedFormatBackup == null ? string.Empty : $" The format it replaced was kept at {undo.ReplacedFormatBackup}");
            }
        }

        // Runs once the database holds the new file.
        public void CompleteCalibreImport(LocalBook localBook)
        {
            var import = localBook?.CalibreImport;
            if (import == null)
            {
                return;
            }

            localBook.CalibreImport = null;
            DeleteReplacedFormatBackup(import);

            if (!import.DeleteSource || !_diskProvider.FileExists(import.SourcePath))
            {
                return;
            }

            try
            {
                _rootFolderWatchingService.ReportFileSystemChangeBeginning(import.SourcePath);
                _diskProvider.DeleteFile(import.SourcePath);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Book was added to Calibre, but the source file could not be removed: {0}", import.SourcePath);
            }
        }

        private void DeleteReplacedFormatBackup(CalibreImportUndo import)
        {
            if (import.ReplacedFormatBackup == null)
            {
                return;
            }

            try
            {
                _diskProvider.DeleteFile(import.ReplacedFormatBackup);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Could not remove the temporary copy {0}", import.ReplacedFormatBackup);
            }
        }

        // An upgrade inside a Calibre library adds the new format to the Calibre book. When the old
        // file was a different format (or a different Calibre book), Calibre must also drop the old
        // format, otherwise its database keeps pointing at the recycled file.
        public void RemoveReplacedCalibreFormat(BookFile replacedFile, BookFile newFile)
        {
            if (_calibre == null || _rootFolderService == null || replacedFile == null ||
                replacedFile.CalibreId <= 0 || replacedFile.Path.IsNullOrWhiteSpace())
            {
                return;
            }

            var oldFormat = Path.GetExtension(replacedFile.Path).TrimStart('.').ToUpperInvariant();
            var newFormat = Path.GetExtension(newFile?.Path ?? string.Empty).TrimStart('.').ToUpperInvariant();
            if (oldFormat.IsNullOrWhiteSpace())
            {
                return;
            }

            try
            {
                var rootFolder = _rootFolderService.GetBestRootFolder(replacedFile.Path);
                if (rootFolder?.IsCalibreLibrary != true || rootFolder.CalibreSettings == null)
                {
                    return;
                }

                // Calibre ids are only comparable within one library.
                var sameCalibreBook = newFile?.CalibreId == replacedFile.CalibreId && newFile.Path.IsNotNullOrWhiteSpace() &&
                    rootFolder.Path.IsParentPath(newFile.Path);
                if (sameCalibreBook && oldFormat == newFormat)
                {
                    // Calibre already replaced this format in place.
                    return;
                }

                // The import moved the old file away first, so a converted format that Calibre has a file
                // for was made from the new one. Its path can differ, as Calibre renames changed titles.
                var isConverted = (rootFolder.CalibreSettings.OutputFormat ?? string.Empty)
                    .Split(',', StringSplitOptions.TrimEntries).Contains(oldFormat, StringComparer.OrdinalIgnoreCase);
                if (isConverted && sameCalibreBook &&
                    GetFormatPath(GetExistingCalibreBook(replacedFile.CalibreId, rootFolder.CalibreSettings), oldFormat) is { } convertedPath &&
                    _diskProvider.FileExists(convertedPath))
                {
                    _logger.Debug("Keeping {0} in Calibre book {1}; it was converted from the new file", oldFormat, replacedFile.CalibreId);
                    return;
                }

                _logger.Debug("Removing replaced {0} format from Calibre book {1}", oldFormat, replacedFile.CalibreId);
                _calibre.RemoveFormats(replacedFile.CalibreId, new[] { oldFormat }, rootFolder.CalibreSettings);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "New file committed, but the replaced {0} format could not be removed from Calibre book {1}", oldFormat, replacedFile.CalibreId);
            }
        }

        private void ReconcileImportReplicas(BookFile bookFile, LocalBook localBook, List<string> replicaPaths)
        {
            // Import replicas belong to the committed ebook row. Preparing/transferring the primary
            // must never mutate an old recording's copies before the replacement commits.
            localBook.PendingReplicaPaths = replicaPaths ?? new List<string>();
        }

        public bool CompleteImportReplicas(BookFile bookFile, LocalBook localBook)
        {
            if (localBook.PendingReplicaPaths == null)
            {
                return false;
            }

            if (bookFile.Id <= 0)
            {
                throw new InvalidOperationException("Ebook replicas require a committed primary BookFile.");
            }

            var confirmedPaths = localBook.ConfirmedReplacementFiles?
                .Where(file => file.BookId == localBook.Book?.Id)
                .SelectMany(file => file.AssociatedPaths ?? new List<string>())
                .ToHashSet(PathEqualityComparer.Instance)
                ?? (bookFile.ReplicaPaths ?? new List<string>()).ToHashSet(PathEqualityComparer.Instance);
            ReconcileReplicaFiles(bookFile, localBook.PendingReplicaPaths,
                confirmedPaths, _configService.CopyUsingHardlinks);
            localBook.PendingReplicaPaths = null;
            return true;
        }

        private void ReconcileReplicaFiles(BookFile bookFile, List<string> desiredReplicaPaths, IReadOnlyCollection<string> confirmedPaths, bool preferHardlinks = true, bool refreshExisting = true)
        {
            if (bookFile.Path.IsNullOrWhiteSpace() || !_diskProvider.FileExists(bookFile.Path))
            {
                _logger.Warn("Keeping all ebook replicas for file {0}: primary file is missing or inaccessible: {1}", bookFile.Id, bookFile.Path);
                throw new FileNotFoundException("Cannot reconcile ebook replicas without the primary file", bookFile.Path);
            }

            desiredReplicaPaths ??= new List<string>();

            var desired = desiredReplicaPaths
                .Where(p => p.IsNotNullOrWhiteSpace())
                .Distinct(PathEqualityComparer.Instance)
                .ToList();

            var existing = (bookFile.ReplicaPaths ?? new List<string>())
                .Where(p => p.IsNotNullOrWhiteSpace() && p.PathNotEquals(bookFile.Path))
                .Distinct(PathEqualityComparer.Instance)
                .ToList();
            var existingSet = new HashSet<string>(existing, PathEqualityComparer.Instance);
            bool CanDelete(string path) => confirmedPaths.Contains(path, PathEqualityComparer.Instance);
            var kept = existing.Where(path => !CanDelete(path)).ToList();

            // Remove stale managed replicas.
            foreach (var oldReplica in existing)
            {
                if (CanDelete(oldReplica) && !desired.Any(p => p.PathEquals(oldReplica)))
                {
                    if (!TryDeleteReplica(oldReplica))
                    {
                        kept.Add(oldReplica);
                    }
                }
            }

            var sourcePath = bookFile.Path;

            // Ensure desired replicas exist on disk.
            foreach (var replicaPath in desired)
            {
                if (replicaPath.PathEquals(sourcePath))
                {
                    continue;
                }

                var isManagedReplica = existingSet.Contains(replicaPath);
                if (_diskProvider.FileExists(replicaPath))
                {
                    // If this is a previously-managed replica, recreate it to keep content in sync with the canonical file
                    // (e.g., after an upgrade/reimport that replaces the ebook).
                    if (isManagedReplica)
                    {
                        if (!refreshExisting)
                        {
                            kept.Add(replicaPath);
                            continue;
                        }
                        if (!CanDelete(replicaPath))
                        {
                            _logger.Warn("Keeping ebook replica not included in replacement confirmation: {0}", replicaPath);
                            continue;
                        }

                        if (!TryDeleteReplica(replicaPath))
                        {
                            kept.Add(replicaPath);
                            continue;
                        }
                    }
                    else
                    {
                        // Don't overwrite (or later delete) user-managed files that happen to collide with our replica path.
                        _logger.Warn("Ebook replica destination already exists, leaving it unmanaged: {0}", replicaPath);
                        continue;
                    }
                }

                try
                {
                    var mode = preferHardlinks ? TransferMode.HardLinkOrCopy : TransferMode.Copy;
                    if (!_diskProvider.FileExists(replicaPath))
                    {
                        _diskTransferService.TransferFile(sourcePath, replicaPath, mode, overwrite: false);
                        _mediaFileAttributeService.SetFilePermissions(replicaPath);
                    }

                    if (_diskProvider.FileExists(replicaPath))
                    {
                        kept.Add(replicaPath);
                    }
                }
                catch (FileAlreadyExistsException)
                {
                    if (isManagedReplica)
                    {
                        kept.Add(replicaPath);
                    }
                    else
                    {
                        _logger.Warn("Ebook replica destination already exists, leaving it unmanaged: {0}", replicaPath);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Failed to create ebook replica: {0}", replicaPath);
                }
            }

            bookFile.ReplicaPaths = kept;
        }

        private bool TryDeleteReplica(string replicaPath)
        {
            if (replicaPath.IsNullOrWhiteSpace())
            {
                return true;
            }

            try
            {
                if (_diskProvider.FileExists(replicaPath))
                {
                    _recycleBinProvider.DeleteFile(replicaPath);
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Failed to delete managed ebook replica; keeping it tracked: {0}", replicaPath);
                return false;
            }
        }

        private BookFile TransferFile(BookFile bookFile, Author author, Book book, string destinationFilePath, TransferMode mode, string authorFolderPath = null)
        {
            Ensure.That(bookFile, () => bookFile).IsNotNull();
            Ensure.That(author, () => author).IsNotNull();
            Ensure.That(destinationFilePath, () => destinationFilePath).IsValidPath(PathValidationType.CurrentOs);

            var bookFilePath = bookFile.Path;

            if (!_diskProvider.FileExists(bookFilePath))
            {
                throw new FileNotFoundException("Book file path does not exist", bookFilePath);
            }

            if (bookFilePath == destinationFilePath)
            {
                throw new SameFilenameException("File not moved, source and destination are the same", bookFilePath);
            }

            var destinationFolder = Path.GetDirectoryName(destinationFilePath);
            if (!destinationFolder.IsNullOrWhiteSpace() && !_diskProvider.FolderWritable(destinationFolder))
            {
                throw BuildFolderWriteAccessException(destinationFilePath, destinationFolder);
            }

            _rootFolderWatchingService.ReportFileSystemChangeBeginning(bookFilePath, destinationFilePath);
            _diskTransferService.TransferFile(bookFilePath, destinationFilePath, mode);

            bookFile.Path = destinationFilePath;

            _updateBookFileService.ChangeFileDateForFile(bookFile, author, book);

            try
            {
                var rootFolderPath = author.GetRootFolderForQuality(bookFile.Quality.Quality);
                if (authorFolderPath.IsNullOrWhiteSpace())
                {
                    TryGetPhysicalAuthorFolder(rootFolderPath, destinationFilePath, out authorFolderPath);
                }

                if (authorFolderPath.IsNotNullOrWhiteSpace())
                {
                    _mediaFileAttributeService.SetFolderLastWriteTime(authorFolderPath, bookFile.DateAdded);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to set last write time");
            }

            _mediaFileAttributeService.SetFilePermissions(destinationFilePath);

            return bookFile;
        }

        private void EnsureTrackFolder(BookFile bookFile, LocalBook localBook, string filePath)
        {
            var rootFolderPath = localBook.Author.GetRootFolderForQuality(bookFile.Quality.Quality);
            if (!TryGetPhysicalAuthorFolder(rootFolderPath, filePath, out var authorFolderPath))
            {
                authorFolderPath = _authorPathBuilder.BuildPathForQuality(localBook.Author, bookFile.Quality.Quality, useExistingRelativeFolder: false);
            }

            EnsureBookFolder(bookFile, localBook.Author, localBook.Book, filePath, authorFolderPath);
        }

        private Edition GetEditionWithBookContext(BookFile bookFile)
        {
            if (bookFile == null)
            {
                return null;
            }

            var edition = bookFile.Edition ?? _editionService.GetEdition(bookFile.EditionId);
            if (edition != null && edition.Book == null && edition.BookId > 0)
            {
                edition = _editionService
                    .GetEditionsByBook(edition.BookId)
                    ?.FirstOrDefault(candidate => candidate.Id == edition.Id) ?? edition;
            }

            return edition;
        }

        internal static bool TryGetPhysicalAuthorFolder(string rootFolderPath, string filePath, out string authorFolderPath)
        {
            authorFolderPath = null;
            if (rootFolderPath.IsNullOrWhiteSpace() ||
                filePath.IsNullOrWhiteSpace() ||
                rootFolderPath.PathEquals(filePath) ||
                !rootFolderPath.IsParentPath(filePath))
            {
                return false;
            }

            var relativePath = Path.GetRelativePath(rootFolderPath, filePath);
            if (relativePath.IsNullOrWhiteSpace() ||
                relativePath == "." ||
                relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }

            var segments = relativePath
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
            {
                return false;
            }

            authorFolderPath = Path.Combine(rootFolderPath, segments[0]);
            return true;
        }

        private static string GetEffectiveMediaType(BookFile bookFile)
        {
            var mediaType = bookFile.MediaType;
            if (mediaType.IsNullOrWhiteSpace() && bookFile.Quality != null)
            {
                mediaType = BookFile.DetermineMediaType(bookFile.Quality);
            }

            return mediaType;
        }

        private void EnsureBookFolder(BookFile bookFile, Author author, Book book, string filePath, string authorFolder)
        {
            var trackFolder = Path.GetDirectoryName(filePath);
            var rootFolderPath = author.GetRootFolderForQuality(bookFile.Quality.Quality);
            var rootFolder = new OsPath(rootFolderPath).FullPath;

            if (!_diskProvider.FolderExists(rootFolder))
            {
                throw new RootFolderNotFoundException(string.Format("Root folder '{0}' was not found.", rootFolder));
            }

            var changed = false;
            var newEvent = new TrackFolderCreatedEvent(author, bookFile);

            _rootFolderWatchingService.ReportFileSystemChangeBeginning(authorFolder, trackFolder);

            if (!_diskProvider.FolderExists(authorFolder))
            {
                CreateFolder(authorFolder);
                newEvent.AuthorFolder = authorFolder;
                changed = true;
            }

            if (authorFolder.PathNotEquals(trackFolder) && !_diskProvider.FolderExists(trackFolder))
            {
                CreateFolder(trackFolder);
                newEvent.TrackFolder = trackFolder;
                changed = true;
            }

            if (changed)
            {
                _eventAggregator.PublishEvent(newEvent);
            }
        }

        private void CreateFolder(string directoryName)
        {
            Ensure.That(directoryName, () => directoryName).IsNotNullOrWhiteSpace();

            var parentFolder = new OsPath(directoryName).Directory.FullPath;
            if (!_diskProvider.FolderExists(parentFolder))
            {
                CreateFolder(parentFolder);
            }

            if (_diskProvider.FolderExists(directoryName))
            {
                _mediaFileAttributeService.SetFolderPermissions(directoryName);
                return;
            }

            if (!_diskProvider.FolderWritable(parentFolder))
            {
                throw BuildFolderCreateAccessException(directoryName, parentFolder);
            }

            try
            {
                _diskProvider.CreateFolder(directoryName);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw BuildFolderCreateAccessException(directoryName, parentFolder, ex);
            }
            catch (IOException ex)
            {
                _logger.Error(ex, "Unable to create directory: {0}", directoryName);
                if (!_diskProvider.FolderExists(directoryName))
                {
                    throw;
                }
            }

            _mediaFileAttributeService.SetFolderPermissions(directoryName);
        }

        private static UnauthorizedAccessException BuildFolderCreateAccessException(string directoryName, string parentFolder, Exception innerException = null)
        {
            var user = ProcessUserInfo.GetUserNameWithIds();
            var dockerEnv = ProcessUserInfo.GetDockerUserEnvSummary();
            var dockerHint = dockerEnv == null ? string.Empty : $" ({dockerEnv})";
            var message = $"Cannot create media folder '{directoryName}' because parent folder '{parentFolder}' is not writable by the Chaptarr process '{user}'{dockerHint}. " +
                          "Fix the host folder ownership/permissions or run Chaptarr with matching PUID/PGID. " +
                          "If you tested this from a Docker shell, make sure you tested as the app user, not root.";

            return innerException == null
                ? new UnauthorizedAccessException(message)
                : new UnauthorizedAccessException(message, innerException);
        }

        private static UnauthorizedAccessException BuildFolderWriteAccessException(string destinationFilePath, string destinationFolder)
        {
            var user = ProcessUserInfo.GetUserNameWithIds();
            var dockerEnv = ProcessUserInfo.GetDockerUserEnvSummary();
            var dockerHint = dockerEnv == null ? string.Empty : $" ({dockerEnv})";
            var message = $"Cannot import media file '{destinationFilePath}' because destination folder '{destinationFolder}' is not writable by the Chaptarr process '{user}'{dockerHint}. " +
                          "Fix the host folder ownership/permissions or run Chaptarr with matching PUID/PGID. " +
                          "If you tested this from a Docker shell, make sure you tested as the app user, not root.";

            return new UnauthorizedAccessException(message);
        }

    }
}
