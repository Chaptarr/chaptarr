using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Common;
using NzbDrone.Core.Books.Commands;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Books.Services;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.Books
{
    public class AuthorScannedHandler : IHandle<AuthorScannedEvent>,
                                        IHandle<AuthorScanSkippedEvent>,
                                        IExecute<BulkSyncFormatMonitoringCommand>
    {
        private readonly IBookMonitoredService _bookMonitoredService;
        private readonly IBookService _bookService;
        private readonly IAuthorService _authorService;
        private readonly IPendingAuthorImportService _pendingImports;
        private readonly IManageCommandQueue _commandQueueManager;
        private readonly IBookAddedService _bookAddedService;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;

        public AuthorScannedHandler(IBookMonitoredService bookMonitoredService,
                                    IAuthorService authorService,
                                    IManageCommandQueue commandQueueManager,
                                    IBookAddedService bookAddedService,
                                    IEventAggregator eventAggregator,
                                    Logger logger,
                                    IBookService bookService,
                                    IPendingAuthorImportService pendingImports)
        {
            _bookMonitoredService = bookMonitoredService;
            _bookService = bookService ?? throw new System.ArgumentNullException(nameof(bookService));
            _authorService = authorService;
            _pendingImports = pendingImports ?? throw new ArgumentNullException(nameof(pendingImports));
            _commandQueueManager = commandQueueManager;
            _bookAddedService = bookAddedService;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        private enum SetupSource
        {
            FolderScan,
            SkippedScan,
            Retry
        }

        private enum ScanCompletion
        {
            Deferred,
            Notify,
            SearchAndNotify
        }

        private ScanCompletion CompleteInitialSetup(Author author)
        {
            if (author.AddOptions.AwaitingMetadata)
            {
                _logger.Info("Retaining initial monitoring and search for author {0} ({1}); the requested catalog has not loaded yet.", author.Name, author.Id);
                return ScanCompletion.SearchAndNotify;
            }

            if (author.AddOptions.InitialFormatSyncNotBefore > DateTime.UtcNow)
            {
                _logger.Debug("Initial format-sync retry for author {0} is not due until {1:O}", author.Id, author.AddOptions.InitialFormatSyncNotBefore);
                return ScanCompletion.Notify;
            }

            var hasMediaSpecificMode = author.AddOptions.AudiobookMonitor.HasValue || author.AddOptions.EbookMonitor.HasValue;
            if (author.AddOptions.AudiobookMonitor.HasValue) ApplyInitialMonitoring(author, BookMediaType.Audiobook);
            if (author.AddOptions.EbookMonitor.HasValue) ApplyInitialMonitoring(author, BookMediaType.Ebook);
            if (!hasMediaSpecificMode && author.AddOptions.Monitor.HasValue) ApplyInitialMonitoring(author);

            if (author.SyncMonitoredAcrossFormats == true)
            {
                // Reconcile after both initial media-side defaults have been applied.
                _bookService.SyncMonitoredAcrossFormats(new List<int> { author.Id });
            }

            if (author.AddOptions.SearchForMissingBooks)
            {
                var options = author.AddOptions;
                var searchSide = !options.IndependentSearchForMissingBooks &&
                    options.AudiobookSetupSearchForMissingBooks != options.EbookSetupSearchForMissingBooks
                    ? options.AudiobookSetupSearchForMissingBooks ? "audiobook" : "ebook"
                    : null;
                if (_commandQueueManager.Push(new MissingBookSearchCommand(author.Id) { MediaType = searchSide }) == null)
                {
                    throw new InvalidOperationException("Initial search command admission was rejected");
                }
            }

            var completedOptions = author.AddOptions;
            author.AddOptions = null;
            try
            {
                _authorService.SetAddOptions(author);
            }
            catch
            {
                author.AddOptions = completedOptions;
                throw;
            }

            return ScanCompletion.SearchAndNotify;
        }

        private static bool ScanStillCoversSetup(Author scanned, Author current, SetupSource source)
        {
            var scannedMediaType = scanned.AddOptions.GetInitialScanMediaType();
            var currentMediaType = current.AddOptions.GetInitialScanMediaType();
            var scannedPaths = scanned.GetScanPaths(scannedMediaType).ToHashSet(PathEqualityComparer.Instance);
            var currentPaths = current.GetScanPaths(currentMediaType);
            // A skipped scan did not see any folders. Its absence check is scoped to that format.
            if (source == SetupSource.SkippedScan)
                return scannedMediaType == currentMediaType && scannedPaths.SetEquals(currentPaths);

            return (scannedMediaType == "all" || scannedMediaType == currentMediaType) && scannedPaths.IsSupersetOf(currentPaths);
        }

        private void ApplyInitialMonitoring(Author author, BookMediaType? mediaType = null)
        {
            var options = author.AddOptions;
            var monitor = options.Monitor;
            var audiobookMonitor = options.AudiobookMonitor;
            var ebookMonitor = options.EbookMonitor;
            _bookMonitoredService.SetBookMonitoredStatus(author, mediaType.HasValue ? new MonitoringOptions
            {
                Monitor = (mediaType == BookMediaType.Audiobook ? audiobookMonitor : ebookMonitor).Value,
                MediaType = mediaType
            } : options, initialSetup: true);
            if (mediaType == BookMediaType.Audiobook) options.AudiobookMonitor = null;
            if (mediaType == BookMediaType.Ebook) options.EbookMonitor = null;
            options.Monitor = null;
            try
            {
                _authorService.SetAddOptions(author);
            }
            catch
            {
                // A failed checkpoint does not prove consumption was durable. Keep
                // its pending choice for failure recording or cancellation propagation.
                options.Monitor = monitor;
                options.AudiobookMonitor = audiobookMonitor;
                options.EbookMonitor = ebookMonitor;
                throw;
            }
        }

        private void RecordSetupFailure(Author author, System.Exception exception)
        {
            var options = author.AddOptions;
            options.InitialFormatSyncFailureCount = System.Math.Min(options.InitialFormatSyncFailureCount, int.MaxValue - 1) + 1;
            options.InitialFormatSyncNotBefore = AuthorRetrySchedule.NextAttempt(options.InitialFormatSyncFailureCount);
            var attempt = options.InitialFormatSyncFailureCount;
            const string message = "Initial setup failed for author {0} ({1}), attempt {2}; retry after {3:O}. Pending setup will be retried.";
            if (AuthorRetrySchedule.ShouldWarn(attempt))
                _logger.Warn(exception, message, author.Name, author.Id, attempt, options.InitialFormatSyncNotBefore);
            else
                _logger.Debug(exception, message, author.Name, author.Id, attempt, options.InitialFormatSyncNotBefore);
            try
            {
                _authorService.SetAddOptions(author);
            }
            catch (System.Exception saveException) when (saveException is not System.OperationCanceledException)
            {
                _logger.Warn(saveException, "Could not save the setup retry schedule for author {0}; the next scan can retry pending setup, but the minute retry schedule was not confirmed", author.Id);
            }
        }

        public void Execute(BulkSyncFormatMonitoringCommand message)
        {
            if (message.InitialSetupAttempt == 0)
            {
                _bookService.SyncMonitoredAcrossFormats(message.AuthorIds);
                return;
            }

            foreach (var author in _authorService.GetExistingAuthors(message.AuthorIds))
            {
                if (author.AddOptions == null) continue;
                HandleScanWithRetry(author, source: SetupSource.Retry);
            }
        }

        private Author ReadSetupAuthor(int id) => _authorService.GetExistingAuthors(new[] { id }).SingleOrDefault();

        private static bool CanScheduleSetupRetry(AddAuthorOptions options) =>
            options is { AwaitingMetadata: false, MetadataUnavailable: false } &&
            !(options.InitialFormatSyncNotBefore > DateTime.UtcNow);

        private static bool IsDueSetupRetry(AddAuthorOptions options) =>
            options.InitialFormatSyncNotBefore.HasValue && CanScheduleSetupRetry(options);

        private ScanCompletion CompleteSavedSetup(Author scanned, bool canCompleteInitialSetup, SetupSource source, out Author author)
        {
            author = scanned;
            using var writer = BookService.EnterWantedEditionLock(scanned, _logger);
            try
            {
                author = ReadSetupAuthor(scanned.Id);
            }
            catch (Exception ex) when (canCompleteInitialSetup && ex is not OperationCanceledException)
            {
                // A failed reload supplies no current settings. Try the read once more
                // while the evidence is still available, before any setup writes.
                _logger.Debug(ex, "Could not reload author {0} after scan; retrying the read", scanned.Id);
                author = ReadSetupAuthor(scanned.Id);
            }

            if (author == null) return ScanCompletion.Deferred;
            if (author.AddOptions == null)
                return source == SetupSource.Retry ? ScanCompletion.Deferred : ScanCompletion.SearchAndNotify;

            if (source == SetupSource.Retry && !IsDueSetupRetry(author.AddOptions))
                return ScanCompletion.Deferred;

            try
            {
                _pendingImports.ReconcileSetupCancellation(author);
            }
            catch (Exception ex) when (canCompleteInitialSetup && ex is not OperationCanceledException)
            {
                // A withdrawal save may have committed even if the caller saw an error.
                // Never rewrite its old options when recording a retry.
                author = ReadSetupAuthor(scanned.Id);
                if (author == null) return ScanCompletion.Deferred;
                if (author.AddOptions == null)
                    return source == SetupSource.Retry ? ScanCompletion.Deferred : ScanCompletion.SearchAndNotify;
                if (!ScanStillCoversSetup(scanned, author, source)) throw;

                if (source == SetupSource.SkippedScan)
                {
                    // No-folder evidence is valid only for its exact scope. Reconcile
                    // once more here so a changed scope can still invalidate that evidence.
                    _logger.Debug(ex, "Could not reconcile cancelled setup for author {0} after a skipped scan; retrying once", author.Id);
                    _pendingImports.ReconcileSetupCancellation(author);
                }
                else
                {
                    var canRetry = source == SetupSource.Retry
                        ? IsDueSetupRetry(author.AddOptions) : CanScheduleSetupRetry(author.AddOptions);
                    if (!canRetry) throw;
                    RecordSetupFailure(author, ex);
                    return ScanCompletion.Notify;
                }
            }

            if (author.AddOptions == null)
                return source == SetupSource.Retry ? ScanCompletion.Deferred : ScanCompletion.SearchAndNotify;

            if (source == SetupSource.Retry && !IsDueSetupRetry(author.AddOptions))
                return ScanCompletion.Deferred;

            if (!canCompleteInitialSetup || !ScanStillCoversSetup(scanned, author, source))
            {
                var setupFolders = author.GetScanPaths(author.AddOptions.GetInitialScanMediaType());
                _logger.Info("Initial monitoring and search for {0} ({1}) stay pending until a scan covers {2}. Use Rescan now on the author page or wait for the daily refresh.",
                    author.Name, author.Id, setupFolders.Count == 0 ? "the configured author folders" : string.Join(", ", setupFolders));
                return ScanCompletion.Deferred;
            }

            try
            {
                return CompleteInitialSetup(author);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordSetupFailure(author, ex);
                return ScanCompletion.Notify;
            }
        }

        private void HandleScanWithRetry(Author author, bool canCompleteInitialSetup = true, SetupSource source = SetupSource.FolderScan)
        {
            var authorId = author.Id;
            try
            {
                var completion = author.AddOptions == null ? ScanCompletion.SearchAndNotify
                    : CompleteSavedSetup(author, canCompleteInitialSetup, source, out author);
                if (completion == ScanCompletion.Deferred) return;
                if (completion == ScanCompletion.SearchAndNotify)
                    _bookAddedService.SearchForRecentlyAdded(authorId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warn(ex, "Could not complete scan handling for author {0}", authorId);
            }

            _eventAggregator.PublishEvent(new AuthorScanCompletedEvent(author));
        }

        public void Handle(AuthorScannedEvent message)
        {
            HandleScanWithRetry(message.Author, message.CanCompleteInitialSetup);
        }

        public void Handle(AuthorScanSkippedEvent message)
        {
            HandleScanWithRetry(message.Author, source: SetupSource.SkippedScan);
        }
    }
}
