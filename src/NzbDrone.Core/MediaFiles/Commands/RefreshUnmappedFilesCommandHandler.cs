using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.ProgressMessaging;

namespace NzbDrone.Core.MediaFiles.Commands
{
    public class RefreshUnmappedFilesCommandHandler : IExecute<RefreshUnmappedFilesCommand>
    {
        private const int MaximumIntermediateProgressUpdates = 100;
        private const int MinimumProgressInterval = 25;

        private readonly IMediaFileService _mediaFileService;
        private readonly IMetadataTagService _metadataTagService;
        private readonly IDiskProvider _diskProvider;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;

        public RefreshUnmappedFilesCommandHandler(
            IMediaFileService mediaFileService,
            IMetadataTagService metadataTagService,
            IDiskProvider diskProvider,
            IEventAggregator eventAggregator,
            Logger logger)
        {
            _mediaFileService = mediaFileService;
            _metadataTagService = metadataTagService;
            _diskProvider = diskProvider;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        public void Execute(RefreshUnmappedFilesCommand message)
        {
            var timer = Stopwatch.StartNew();
            var selection = message.UnmappedFiles ?? new UnmappedFilesSelection { Scope = "all" };
            var files = ResolveUnmappedFiles(selection, message.MediaType);

            if (!files.Any())
            {
                _logger.Info("[UNMAPPED-REFRESH] No currently unmapped files matched scope '{0}' and mediaType '{1}', reread=0, reused=0, elapsedMs={2}",
                    selection.Scope,
                    message.MediaType ?? "all", timer.ElapsedMilliseconds);
                return;
            }

            var reads = new UnmappedFileStoredEvidence(_diskProvider, _metadataTagService, _logger, "[UNMAPPED-REFRESH]");
            var processed = 0;
            var progressInterval = GetProgressInterval(files.Count);

            PublishProgress("Refreshing file metadata", processed, files.Count, null);

            foreach (var file in files)
            {
                reads.TryRefresh(file, out _);
                processed++;
                if (ShouldPublishProgress(processed, files.Count, progressInterval))
                {
                    PublishProgress("Refreshing file metadata", processed, files.Count, file.Path);
                }
            }

            reads.Save(_mediaFileService);
            _logger.Info("[UNMAPPED-REFRESH] Refresh complete: selected={0}, updated={1}, unavailablePreserved={2}, unchanged={3}, failed={4}, reread={5}, reused={6}, elapsedMs={7}",
                files.Count, reads.Updated, reads.Unavailable, reads.Reread + reads.Reused - reads.Updated,
                reads.Failed, reads.Reread, reads.Reused, timer.ElapsedMilliseconds);

            PublishProgress("File metadata refresh complete", files.Count, files.Count, null);
        }

        private static int GetProgressInterval(int total)
        {
            if (total <= MinimumProgressInterval)
            {
                return 1;
            }

            return Math.Max(MinimumProgressInterval, (int)Math.Ceiling(total / (double)MaximumIntermediateProgressUpdates));
        }

        private static bool ShouldPublishProgress(int processed, int total, int interval)
        {
            return processed == 1 || processed == total || processed % interval == 0;
        }

        private void PublishProgress(string message, int current, int total, string path)
        {
            try
            {
                _eventAggregator.PublishEvent(new ImportStageProgressEvent(ImportStage.MatchingBooks, message, current, total)
                {
                    ProcessedBookFolders = current,
                    TotalBookFolders = total,
                    CurrentItemName = string.IsNullOrWhiteSpace(path) ? null : System.IO.Path.GetFileName(path),
                    CurrentItemType = "file",
                    CommandId = ProgressMessageContext.CommandModel?.Id
                });
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "[UNMAPPED-REFRESH] Could not publish refresh progress");
            }
        }

        private List<BookFile> ResolveUnmappedFiles(UnmappedFilesSelection selection, string mediaType)
        {
            return UnmappedFileSelectionResolver.ResolveRows(
                _mediaFileService,
                selection,
                mediaType,
                _logger,
                "[UNMAPPED-REFRESH]");
        }
    }
}
