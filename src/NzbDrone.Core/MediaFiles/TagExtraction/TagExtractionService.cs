using System;
using System.Collections.Generic;
using System.Linq;
using NLog;

namespace NzbDrone.Core.MediaFiles.TagExtraction
{
    public interface ITagExtractionService
    {
        Dictionary<string, List<string>> ExtractTags(string path);
        (Dictionary<string, List<string>> Tags, int? DurationSeconds) ExtractTagsAndDuration(string path);
        TagExtractionResult ExtractTagsWithResult(string path);
        TagExtractionResult ExtractTagsAndDurationWithResult(string path);
    }

    public class TagExtractionService : ITagExtractionService
    {
        private readonly IEnumerable<ITagExtractor> _extractors;
        private readonly IAudioDurationResolver _durationResolver;
        private readonly Logger _logger;

        public TagExtractionService(
            IEnumerable<ITagExtractor> extractors,
            IAudioDurationResolver durationResolver,
            Logger logger)
        {
            _extractors = extractors;
            _durationResolver = durationResolver;
            _logger = logger;
        }

        public Dictionary<string, List<string>> ExtractTags(string path)
        {
            return RequireSuccess(ExtractTagsWithResult(path), path).Tags;
        }

        public (Dictionary<string, List<string>> Tags, int? DurationSeconds) ExtractTagsAndDuration(string path)
        {
            var result = RequireSuccess(ExtractTagsAndDurationWithResult(path), path);
            return (result.Tags, result.DurationSeconds);
        }

        public TagExtractionResult ExtractTagsWithResult(string path)
        {
            return Extract(path, includeDuration: false);
        }

        public TagExtractionResult ExtractTagsAndDurationWithResult(string path)
        {
            return Extract(path, includeDuration: true);
        }

        private TagExtractionResult Extract(string path, bool includeDuration)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var isMp3 = includeDuration && Mp3DurationReader.IsMp3Path(path);
            int? durationSeconds = null;
            AudioDurationSource? mp3DurationSource = null;

            if (isMp3)
            {
                var resolution = _durationResolver.ResolveMp3(path);
                durationSeconds = MediaDuration.FromTimeSpan(resolution.Duration);
                if (resolution.HasDuration)
                {
                    mp3DurationSource = resolution.Source;
                }
            }

            TagExtractionResult previous = null;
            Exception lastError = null;
            var attempted = 0;

            foreach (var extractor in _extractors.OrderBy(extractor => extractor.Priority))
            {
                // Availability is deliberately checked just-in-time. In the normal TagLibSharp-success
                // path this avoids even probing the external FFprobe process.
                if (!SafeAvailable(extractor))
                {
                    continue;
                }

                attempted++;
                try
                {
                    Dictionary<string, List<string>> tags;
                    int? extractedDuration = null;

                    if (includeDuration && !isMp3 && extractor is ITagExtractorWithDuration withDuration)
                    {
                        (tags, extractedDuration) = withDuration.ExtractTagsAndDuration(path);
                    }
                    else
                    {
                        tags = extractor.ExtractTags(path);
                    }

                    tags ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    TagExclusionPolicy.Clean(tags);
                    TagCanonicalizer.AddCanonicalKeys(tags);

                    if (!durationSeconds.HasValue && extractedDuration.HasValue && extractedDuration.Value > 0)
                    {
                        durationSeconds = extractedDuration;
                    }

                    // A fallback supplements a display-only read. Never discard fields from either reader.
                    var disposition = TagExtractionResult.Classify(tags);
                    var source = extractor.Name;
                    if (previous != null)
                    {
                        foreach (var (key, values) in tags)
                        {
                            if (!previous.Tags.TryAdd(key, values)) previous.Tags.MergeTags(key, values);
                        }

                        tags = previous.Tags;
                        if (disposition == TagExtractionDisposition.Tagless)
                        {
                            source = previous.Extractor;
                            disposition = previous.Disposition;
                        }
                    }

                    var current = new TagExtractionResult(tags, durationSeconds, disposition, source);
                    if (disposition == TagExtractionDisposition.Evidence)
                    {
                        sw.Stop();
                        LogResult(current, path, sw.ElapsedMilliseconds, mp3DurationSource);
                        return current;
                    }

                    previous = current;

                    _logger.Debug("[TAG-EXTRACT] {0} produced {1} metadata for '{2}', trying next",
                        extractor.Name,
                        disposition == TagExtractionDisposition.NoisyOnly ? "excluded-only" : "no",
                        System.IO.Path.GetFileName(path));
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _logger.Warn(ex, "[TAG-EXTRACT] {0} failed for '{1}', trying next if possible", extractor.Name, path);
                }
            }

            sw.Stop();
            if (previous != null)
            {
                LogResult(previous, path, sw.ElapsedMilliseconds, mp3DurationSource);
                return previous;
            }

            var failure = new TagExtractionResult(
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
                durationSeconds,
                TagExtractionDisposition.Failed,
                error: lastError ?? new InvalidOperationException(attempted == 0 ? "No tag extractors available" : "All tag extractors failed"));

            _logger.Warn("[TAG-EXTRACT] {0} for '{1}' after {2} extractor attempt(s) in {3}ms",
                TagExtractionResult.FailureReason,
                path,
                attempted,
                sw.ElapsedMilliseconds);
            return failure;
        }

        private void LogResult(TagExtractionResult result, string path, long elapsedMilliseconds, AudioDurationSource? mp3DurationSource)
        {
            _logger.Debug("[TAG-EXTRACT] {0} returned {1} ({2} keys) from '{3}' in {4}ms (duration={5})",
                result.Extractor,
                result.Disposition,
                result.Tags.Count,
                System.IO.Path.GetFileName(path),
                elapsedMilliseconds,
                result.DurationSeconds.HasValue
                    ? $"{result.DurationSeconds.Value}s{(mp3DurationSource.HasValue ? $" ({mp3DurationSource.Value})" : string.Empty)}"
                    : "null");
        }

        private static TagExtractionResult RequireSuccess(TagExtractionResult result, string path)
        {
            if (result?.Succeeded == true)
            {
                return result;
            }

            throw new TagExtractionException(path, result?.Error);
        }

        private static bool SafeAvailable(ITagExtractor extractor)
        {
            try { return extractor.IsAvailable; } catch { return false; }
        }
    }
}
