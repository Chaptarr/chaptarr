using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using NLog;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.Commands
{
    internal static class UnmappedFileStoredEvidence
    {
        internal static bool TryRefresh(
            BookFile file,
            IFileInfo fileInfo,
            IMetadataTagService metadataTagService,
            Logger logger,
            string logPrefix,
            out bool changed)
        {
            changed = false;
            try
            {
                // Manual Refresh, Retry and author re-add must pick up new readers even
                // when a previous reader cached an incomplete set at this exact mtime.
                var (tags, duration) = metadataTagService.ReadFreshTagsAndDuration(fileInfo);
                var fileChanged = MediaFileFreshness.HasChanged(file, fileInfo);
                if (!fileChanged && !MediaDuration.HasDuration(duration))
                    duration = MediaDuration.GetStoredDurationSeconds(file);

                var valuesChanged = file.AllTags?.Count != tags.Count ||
                    file.AllTags.Any(pair => pair.Value == null || !tags.TryGetValue(pair.Key, out var fresh) ||
                                             !pair.Value.SequenceEqual(fresh));
                var mediaDuration = TimeSpan.FromSeconds(duration ?? 0);
                changed = fileChanged || valuesChanged || file.DurationSeconds != duration ||
                          (file.MediaInfo != null && file.MediaInfo.Duration != mediaDuration) ||
                          file.Quality == null || string.IsNullOrWhiteSpace(file.MediaType);

                file.AllTags = tags;
                if (!changed) return true;

                file.Size = fileInfo.Length;
                file.Modified = MediaFileFreshness.GetLastWriteUtc(fileInfo);
                file.DurationSeconds = duration;
                if (file.MediaInfo != null || duration.HasValue)
                {
                    file.MediaInfo ??= new MediaInfoModel();
                    file.MediaInfo.Duration = mediaDuration;
                }

                file.Quality ??= new QualityModel { Quality = MediaFileExtensions.GetQualityForExtension(Path.GetExtension(file.Path)) };
                if (string.IsNullOrWhiteSpace(file.MediaType)) file.MediaType = BookFile.DetermineMediaType(file.Quality);

                logger.Debug("{0} Refreshed '{1}' (fileChanged={2}, tags={3}, duration={4})",
                    logPrefix, file.Path, fileChanged, tags.Count, duration);
                return true;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "{0} Could not read metadata for '{1}', skipping this file", logPrefix, file.Path);
                return false;
            }
        }
    }
}
