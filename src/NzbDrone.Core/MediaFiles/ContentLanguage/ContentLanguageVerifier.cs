using System.Collections.Generic;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Services;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Profiles.Metadata;
using NzbDrone.Core.Qualities;

namespace NzbDrone.Core.MediaFiles.ContentLanguage
{
    public interface IContentLanguageVerifier
    {
        /// <summary>
        /// Returns a rejection when the downloaded files are confidently written in a language that the
        /// author's metadata profile does not allow, otherwise null. Disabled unless
        /// <see cref="IConfigService.VerifyContentLanguageOnImport"/> is on.
        /// </summary>
        Rejection Verify(Author author, BookMediaType? targetMedia, IEnumerable<string> paths,
            IReadOnlyDictionary<string, Dictionary<string, List<string>>> tagsByPath = null);
    }

    public class ContentLanguageVerifier : IContentLanguageVerifier
    {
        public const string RejectionCategory = "ContentLanguageMismatch";

        private readonly IConfigService _configService;
        private readonly IMetadataProfileService _metadataProfileService;
        private readonly Logger _logger;

        public ContentLanguageVerifier(IConfigService configService, IMetadataProfileService metadataProfileService, Logger logger)
        {
            _configService = configService;
            _metadataProfileService = metadataProfileService;
            _logger = logger;
        }

        public Rejection Verify(Author author, BookMediaType? targetMedia, IEnumerable<string> paths,
            IReadOnlyDictionary<string, Dictionary<string, List<string>>> tagsByPath = null)
        {
            if (!_configService.VerifyContentLanguageOnImport || author == null || paths == null)
            {
                return null;
            }

            var detected = new Dictionary<string, string>();
            HashSet<string> allowed = null;
            string profileName = null;

            foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct())
            {
                var media = QualityMediaTypeHelper.GetMediaTypeFromPath(path) ?? targetMedia;
                if (!media.HasValue)
                {
                    continue;
                }

                var profile = GetMetadataProfile(author, media.Value);
                if (profile == null)
                {
                    continue;
                }

                EditionMetadataProfileFilter.ParseAllowedLanguages(profile.AllowedLanguages,
                    out var allowedLanguages, out _, out var configured, out _);
                if (!configured || allowedLanguages.Count == 0)
                {
                    continue;
                }

                Dictionary<string, List<string>> tags = null;
                tagsByPath?.TryGetValue(path, out tags);

                var language = ContentLanguageDetector.Detect(path, tags);
                if (language == null)
                {
                    _logger.Debug("[CONTENT-LANGUAGE] Language of '{0}' could not be determined confidently, allowing", path);
                    continue;
                }

                detected[path] = language;
                allowed ??= new HashSet<string>(allowedLanguages);
                allowed.UnionWith(allowedLanguages);
                profileName ??= profile.Name;
            }

            // Reject only when every file we could classify is in a disallowed language.
            if (detected.Count == 0 || allowed == null || detected.Values.Any(allowed.Contains))
            {
                return null;
            }

            var languages = string.Join(", ", detected.Values.Distinct().Select(LanguageName));
            var expected = string.Join(", ", allowed.Select(LanguageName));
            var examples = string.Join(", ", detected.Keys.Take(3).Select(Path.GetFileName));
            var message = $"Content language mismatch: detected {languages}, metadata profile '{profileName}' allows {expected} ({examples})";

            _logger.Info("[CONTENT-LANGUAGE] {0}", message);

            return new Rejection(message) { Category = RejectionCategory };
        }

        private MetadataProfile GetMetadataProfile(Author author, BookMediaType mediaType)
        {
            var loaded = mediaType == BookMediaType.Ebook
                ? author.EbookMetadataProfile?.Value
                : author.AudiobookMetadataProfile?.Value;

            if (loaded != null)
            {
                return loaded;
            }

            var profileId = mediaType == BookMediaType.Ebook
                ? author.EbookMetadataProfileId
                : author.AudiobookMetadataProfileId;

            if (!profileId.HasValue || profileId.Value <= 0 || !_metadataProfileService.Exists(profileId.Value))
            {
                return null;
            }

            return _metadataProfileService.Get(profileId.Value);
        }

        private static string LanguageName(string code)
        {
            return Parser.IsoLanguages.Find(code)?.EnglishName ?? code;
        }
    }
}
