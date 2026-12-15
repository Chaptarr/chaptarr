using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.Commands
{
    internal sealed class UnmappedFileStoredEvidence(
        IDiskProvider diskProvider, IMetadataTagService metadataTagService, Logger logger, string logPrefix)
    {
        // Bump only when audio or ebook extraction changes the evidence we save.
        internal const int ReaderVersion = 1;

        private readonly List<BookFile> _updated = new();
        private readonly List<BookFile> _versionOnly = new();

        public int Updated => _updated.Count;
        public int Reread => Updated + _versionOnly.Count;
        public int Reused { get; private set; }
        public int Unavailable { get; private set; }
        public int Failed { get; private set; }

        public void Save(IMediaFileService media)
        {
            if (_updated.Count > 0) media.Update(_updated);
            if (_versionOnly.Count > 0) media.UpdateMediaInfo(_versionOnly);
        }

        public bool TryRefresh(BookFile file, out IFileInfo fileInfo)
        {
            fileInfo = null;
            try
            {
                fileInfo = diskProvider.GetFileInfo(file.Path);
                if (fileInfo == null || !fileInfo.Exists)
                {
                    Unavailable++;
                    logger.Warn("{0}[FILE-NOT-VISIBLE] Leaving unmapped row unchanged for '{1}'. A trustworthy root scan owns missing-file cleanup.", logPrefix, file.Path);
                    return false;
                }

                // Other writers can advance BookFile's size and timestamp without reading tags.
                var modified = MediaFileFreshness.GetLastWriteUtc(fileInfo);
                var size = fileInfo.Length;
                var last = file.MediaInfo?.TagRead;
                var sameFile = last != null && modified != default && last.Size == size && last.ModifiedUtcTicks == modified.Ticks;
                if (sameFile && last.ReaderVersion == ReaderVersion && file.AllTags != null)
                {
                    Reused++;
                    return true;
                }

                var (tags, duration) = metadataTagService.ReadFreshTagsAndDuration(fileInfo);
                var fileChanged = MediaFileFreshness.HasChanged(file, size, modified) || (last != null && !sameFile);
                if (!fileChanged && !MediaDuration.HasDuration(duration))
                    duration = MediaDuration.GetStoredDurationSeconds(file);

                var valuesChanged = file.AllTags?.Count != tags.Count ||
                    file.AllTags.Any(pair => pair.Value == null || !tags.TryGetValue(pair.Key, out var fresh) ||
                                             !pair.Value.SequenceEqual(fresh));
                var mediaDuration = TimeSpan.FromSeconds(duration ?? 0);
                var changed = fileChanged || valuesChanged || file.DurationSeconds != duration ||
                          (file.MediaInfo != null && file.MediaInfo.Duration != mediaDuration) ||
                          file.Quality == null || string.IsNullOrWhiteSpace(file.MediaType);

                file.AllTags = tags;
                file.MediaInfo ??= new MediaInfoModel();
                file.MediaInfo.Duration = mediaDuration;
                file.MediaInfo.TagRead = new FileTagRead(ReaderVersion, size, modified.Ticks);
                if (!changed)
                {
                    _versionOnly.Add(file);
                    return true;
                }

                file.Size = size;
                file.Modified = modified;
                file.DurationSeconds = duration;
                file.Quality ??= new QualityModel { Quality = MediaFileExtensions.GetQualityForExtension(Path.GetExtension(file.Path)) };
                if (string.IsNullOrWhiteSpace(file.MediaType)) file.MediaType = BookFile.DetermineMediaType(file.Quality);

                _updated.Add(file);
                logger.Debug("{0} Refreshed '{1}' (fileChanged={2}, tags={3}, duration={4})",
                    logPrefix, file.Path, fileChanged, tags.Count, duration);
                return true;
            }
            catch (Exception ex)
            {
                Failed++;
                logger.Warn(ex, "{0} Could not read metadata for '{1}', skipping this file", logPrefix, file.Path);
                return false;
            }
        }
    }
}
