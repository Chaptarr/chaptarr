using System;
using System.Collections.Generic;
using System.Linq;
using Chaptarr.Api.V1.Books;
using Chaptarr.Api.V1.MediaTypes;
using Chaptarr.Http.Middleware;
using Chaptarr.Http.REST;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Books;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Validation;
using Swashbuckle.AspNetCore.Annotations;

namespace Chaptarr.Api.V1.Author
{
    public class AuthorResource : RestResource
    {
        internal string ResolvedWriteMediaType { get; set; }

        //Todo: Sorters should be done completely on the client
        //Todo: Is there an easy way to keep IgnoreArticlesWhenSorting in sync between, Series, History, Missing?
        //Todo: We should get the entire Profile instead of ID and Name separately
        public AuthorStatusType Status { get; set; }

        public bool Ended => AuthorExtensions.GetLifeStatus(Died) == AuthorStatusType.Ended;

        public string AuthorName { get; set; }
        public string AuthorNameLastFirst { get; set; }
        public string ForeignAuthorId { get; set; }
        public string TitleSlug { get; set; }
        public string Overview { get; set; }
        public string Disambiguation { get; set; }
        public DateTime? Born { get; set; }
        public DateTime? Died { get; set; }
        [SwaggerSchema("When the metadata server last published a change to this author's catalog. Submitted values are ignored.", ReadOnly = true)]
        public DateTime? MetadataLastChanged { get; set; }
        public List<Links> Links { get; set; }

        public BookResource NextBook { get; set; }
        public BookResource LastBook { get; set; }

        public List<MediaCover> Images { get; set; }

        public string RemotePoster { get; set; }

        //View & Edit
        public string Path { get; set; }
        // Readarr/Seerr compatibility (single profile + root folder)
        public int? QualityProfileId { get; set; }
        public int? AudiobookQualityProfileId { get; set; }
        public int? EbookQualityProfileId { get; set; }
        public int? MetadataProfileId { get; set; }  // DEPRECATED: Made nullable to handle legacy data gracefully
        
        // Per-type metadata profiles
        public int? AudiobookMetadataProfileId { get; set; }
        public int? EbookMetadataProfileId { get; set; }

        //Editing Only
        public bool Monitored { get; set; }
        // Author-level monitoring gates. NULL means unconfigured; false is an explicit pause.
        public bool? AudiobookMonitored { get; set; }
        // One-time action for the catalog in an add/import request; not persisted on Author.
        public MonitorTypes? AudiobookMonitorExistingMode { get; set; }
        public bool? EbookMonitored { get; set; }
        // One-time action for the catalog in an add/import request; not persisted on Author.
        public MonitorTypes? EbookMonitorExistingMode { get; set; }
        public NewItemMonitorTypes? AudiobookMonitorNewItems { get; set; }
        public NewItemMonitorTypes? EbookMonitorNewItems { get; set; }
        // Deprecated wire aliases for pre-binary Chaptarr clients. These are
        // translated at the resource boundary and are never persisted.
        public int? AudiobookMonitorExisting { get; set; }
        public bool? AudiobookMonitorFuture { get; set; }
        public int? EbookMonitorExisting { get; set; }
        public bool? EbookMonitorFuture { get; set; }
        public bool? SyncMonitoredAcrossFormats { get; set; }

        public string AudiobookRootFolderPath { get; set; }
        public string EbookRootFolderPath { get; set; }
        // Readarr/Seerr compatibility (single root folder)
        public string RootFolderPath { get; set; }
        // Readarr/Seerr compatibility (monitor mode string, e.g. "none")
        public string MonitorNewItems { get; set; }
        public string Folder { get; set; }
        public string AudiobookFolder { get; set; }
        public string EbookFolder { get; set; }
        public List<string> Genres { get; set; }
        [SwaggerSchema("Author spellings supplied by the metadata server; submitted values are ignored.", ReadOnly = true)]
        public List<string> Pseudonyms { get; set; }
        public string CleanName { get; set; }
        public string SortName { get; set; }
        public string SortNameLastFirst { get; set; }

        public HashSet<int> Tags { get; set; }
        public HashSet<int> AudiobookTags { get; set; }
        public HashSet<int> EbookTags { get; set; }
        public DateTime Added { get; set; }
        public AddAuthorOptions AddOptions { get; set; }
        [SwaggerSchema(ReadOnly = true)]
        public List<string> InitialScanPaths { get; set; }
        public Ratings Ratings { get; set; }
        public string LastSelectedMediaType { get; set; }
        public string SelectedPosterHash { get; set; }

        public AuthorStatisticsResource Statistics { get; set; }
        // Per-media-type statistics for live UI updates without full refetch
        public AuthorStatisticsResource AudiobookStatistics { get; set; }
        public AuthorStatisticsResource EbookStatistics { get; set; }

        // Optional warning returned by certain operations (e.g. v1 author import hydration).
        // When set, the operation succeeded but additional follow-up may be required.
        public string HydrationWarning { get; set; }
    }

    public static class AuthorResourceMapper
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        public static AuthorResource ToResource(this NzbDrone.Core.Books.Author model)
        {
            return model.ToResource(null);
        }

        public static AuthorResource ToResource(this NzbDrone.Core.Books.Author model, ReadarrFacadeContext facadeContext)
        {
            if (model == null)
            {
                return null;
            }

            // Do not expose a provider placeholder while an existing row waits for the
            // startup repair or its next metadata refresh to scrub persistence.
            var displayImages = MediaCoverRendition.SelectCandidates(model.Images).ToList();

            var resource = new AuthorResource
            {
                Id = model.Id,

                AuthorName = model.Name,
                AuthorNameLastFirst = model.NameLastFirst,

                // Read-only: server-supplied spellings; updates never write this field.
                Pseudonyms = CloneStringList(model.Pseudonyms),
                SortName = model.SortName,
                SortNameLastFirst = model.SortNameLastFirst,

                Status = AuthorExtensions.GetLifeStatus(model.Died),
                Overview = model.Overview,
                Disambiguation = model.Disambiguation,
                Born = model.Born,
                Died = model.Died,
                MetadataLastChanged = model.LastUpdated,

                Images = displayImages.JsonClone(),

                Path = model.Path,
                AudiobookQualityProfileId = model.AudiobookQualityProfileId,
                EbookQualityProfileId = model.EbookQualityProfileId,
                MetadataProfileId = model.MetadataProfileId,
                AudiobookMetadataProfileId = model.AudiobookMetadataProfileId,
                EbookMetadataProfileId = model.EbookMetadataProfileId,
                Links = CloneLinks(model.Links),

                // The legacy aggregate is a projection for Readarr-compatible clients;
                // never let a stale stored value override the per-media gates.
                Monitored = model.IsMonitoredFromMediaSettings(),
                AudiobookMonitored = model.AudiobookMonitored,
                AudiobookMonitorNewItems = model.AudiobookMonitorNewItems,
                EbookMonitored = model.EbookMonitored,
                EbookMonitorNewItems = model.EbookMonitorNewItems,
                AudiobookMonitorExisting = ToLegacyMonitorExisting(model.AudiobookMonitored, model.AudiobookMonitorNewItems),
                AudiobookMonitorFuture = ToLegacyMonitorFuture(model.AudiobookMonitorNewItems),
                EbookMonitorExisting = ToLegacyMonitorExisting(model.EbookMonitored, model.EbookMonitorNewItems),
                EbookMonitorFuture = ToLegacyMonitorFuture(model.EbookMonitorNewItems),
                SyncMonitoredAcrossFormats = model.SyncMonitoredAcrossFormats,

                CleanName = model.CleanName,
                ForeignAuthorId = BuildForeignAuthorId(model, facadeContext),
                TitleSlug = model.TitleSlug,

                AudiobookRootFolderPath = model.AudiobookRootFolderPath?.GetCleanPath(),
                EbookRootFolderPath = model.EbookRootFolderPath?.GetCleanPath(),
                AudiobookFolder = model.AudiobookPath?.GetCleanPath(),
                EbookFolder = model.EbookPath?.GetCleanPath(),
                Genres = CloneStringList(model.Genres),
                AudiobookTags = CloneTags(model.AudiobookTags),
                EbookTags = CloneTags(model.EbookTags),
                Added = model.Added,
                AddOptions = model.AddOptions,
                InitialScanPaths = model.AddOptions != null && !model.AddOptions.AwaitingMetadata
                    ? model.GetScanPaths(model.AddOptions.GetInitialScanMediaType()) : new List<string>(),
                Ratings = CloneRatings(model.Ratings),
                LastSelectedMediaType = model.LastSelectedMediaType,
                SelectedPosterHash = model.SelectedPosterHash,

                Statistics = new AuthorStatisticsResource()
            };

            var useLegacyTags = model.AudiobookTags == null && model.EbookTags == null && model.Tags != null;
            if (useLegacyTags)
            {
                resource.AudiobookTags = new HashSet<int>(model.Tags);
                resource.EbookTags = new HashSet<int>(model.Tags);
            }

            resource.Tags = useLegacyTags ? new HashSet<int>(model.Tags) : model.GetCombinedTags();
            ApplyFacadeProjection(resource, model, facadeContext);

            // Compute stable hashes for images if not already present
            if (resource.Images != null)
            {
                foreach (var image in resource.Images)
                {
                    image.Hash = AuthorImageHashHelper.ComputeStableImageHash(image.Url, image.CoverType);
                }
            }

            if (!string.IsNullOrWhiteSpace(resource.SelectedPosterHash) &&
                !resource.Images.Any(image => image.Hash == resource.SelectedPosterHash))
            {
                resource.SelectedPosterHash = null;
            }

            return resource;
        }

        private static string BuildForeignAuthorId(NzbDrone.Core.Books.Author model, ReadarrFacadeContext facadeContext)
        {
            if (facadeContext?.IsHardcover == true)
            {
                var hardcoverAuthorId = TryNormalizeProviderId(model?.HardcoverAuthorId, "hc");
                if (!string.IsNullOrWhiteSpace(hardcoverAuthorId))
                {
                    return StripProviderPrefix(hardcoverAuthorId);
                }

                WarnMissingFacadeAuthorId("hc", model);
                return string.Empty;
            }

            if (facadeContext?.IsGoodreads == true)
            {
                var goodreadsAuthorId = TryNormalizeProviderId(model?.GoodreadsAuthorId, "gr");
                if (!string.IsNullOrWhiteSpace(goodreadsAuthorId))
                {
                    return StripProviderPrefix(goodreadsAuthorId);
                }

                WarnMissingFacadeAuthorId("gr", model);
                return string.Empty;
            }

            return AuthorIdentity.GetPreferredProviderId(model) ?? string.Empty;
        }

        private static void ApplyFacadeProjection(AuthorResource resource, NzbDrone.Core.Books.Author model, ReadarrFacadeContext facadeContext)
        {
            if (facadeContext?.MediaType == "audiobook")
            {
                resource.QualityProfileId = resource.AudiobookQualityProfileId;
                resource.MetadataProfileId = resource.AudiobookMetadataProfileId ?? resource.MetadataProfileId;
                resource.RootFolderPath = resource.AudiobookRootFolderPath;
                resource.Tags = resource.AudiobookTags ?? new HashSet<int>();
                resource.Monitored = model.AudiobookMonitored == true;
                resource.MonitorNewItems = ToMonitorNewItems(model.AudiobookMonitorNewItems);
            }
            else if (facadeContext?.MediaType == "ebook")
            {
                resource.QualityProfileId = resource.EbookQualityProfileId;
                resource.MetadataProfileId = resource.EbookMetadataProfileId ?? resource.MetadataProfileId;
                resource.RootFolderPath = resource.EbookRootFolderPath;
                resource.Tags = resource.EbookTags ?? new HashSet<int>();
                resource.Monitored = model.EbookMonitored == true;
                resource.MonitorNewItems = ToMonitorNewItems(model.EbookMonitorNewItems);
            }
        }

        private static string ToMonitorNewItems(NewItemMonitorTypes? monitorNewItems)
        {
            return monitorNewItems switch
            {
                NewItemMonitorTypes.All => "all",
                NewItemMonitorTypes.New => "new",
                NewItemMonitorTypes.None => "none",
                _ => null
            };
        }

        private static int? ToLegacyMonitorExisting(bool? monitored, NewItemMonitorTypes? monitorNewItems)
        {
            return monitored switch
            {
                false => 0,
                true when monitorNewItems == NewItemMonitorTypes.All => 1,
                true => 2,
                _ => null
            };
        }

        private static bool? ToLegacyMonitorFuture(NewItemMonitorTypes? monitorNewItems)
        {
            return monitorNewItems switch
            {
                NewItemMonitorTypes.All or NewItemMonitorTypes.New => true,
                NewItemMonitorTypes.None => false,
                _ => null
            };
        }

        internal static NewItemMonitorTypes? ParseMonitorNewItems(string monitorNewItems)
        {
            if (string.IsNullOrWhiteSpace(monitorNewItems))
            {
                return null;
            }

            return monitorNewItems.Trim().ToLowerInvariant() switch
            {
                "all" => NewItemMonitorTypes.All,
                "new" => NewItemMonitorTypes.New,
                "none" => NewItemMonitorTypes.None,
                _ => null
            };
        }

        private static string TryNormalizeProviderId(string value, string prefix)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            try
            {
                return ProviderIdHelper.Normalize(value, prefix);
            }
            catch
            {
                return null;
            }
        }

        private static string StripProviderPrefix(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return value;
            }

            var idx = value.IndexOf(':');
            return idx > 0 ? value.Substring(idx + 1) : value;
        }

        private static void WarnMissingFacadeAuthorId(string dialect, NzbDrone.Core.Books.Author model)
        {
            Logger.Debug("[ReadarrFacade] Cannot emit author identity in {0} dialect for localAuthorId={1} name='{2}'. Omitting compatibility ID instead of falling back across providers.",
                dialect,
                model?.Id ?? 0,
                model?.Name ?? string.Empty);
        }

        private static List<Links> CloneLinks(List<Links> links)
        {
            return links?.Select(link => link == null ? null : new Links
            {
                Name = link.Name,
                Url = link.Url
            }).ToList() ?? new List<Links>();
        }

        private static List<string> CloneStringList(List<string> values)
        {
            return values?.ToList() ?? new List<string>();
        }

        private static HashSet<int> CloneTags(HashSet<int> tags)
        {
            return tags != null ? new HashSet<int>(tags) : new HashSet<int>();
        }

        private static Ratings CloneRatings(Ratings ratings)
        {
            if (ratings == null)
            {
                return new Ratings();
            }

            return new Ratings
            {
                Votes = ratings.Votes,
                Value = ratings.Value
            };
        }

        public static NzbDrone.Core.Books.Author ToModel(this AuthorResource resource)
        {
            return resource.ToModel((ReadarrFacadeContext)null);
        }

        public static NzbDrone.Core.Books.Author ToModel(this AuthorResource resource, ReadarrFacadeContext facadeContext, string mediaType = null)
        {
            if (resource == null)
            {
                return null;
            }

            NormalizeLegacySingleFields(resource, facadeContext, mediaType);

            // Parse provider IDs from ForeignAuthorId - keep the full ID with prefix
            string hardcoverAuthorId = null;
            string goodreadsAuthorId = null;
            string openLibraryAuthorId = null;
            string googleBooksAuthorId = null;
            string audnexusAuthorId = null;
            if (!string.IsNullOrWhiteSpace(resource.ForeignAuthorId))
            {
                if (long.TryParse(resource.ForeignAuthorId, out _) && facadeContext != null)
                {
                    if (facadeContext.IsHardcover)
                    {
                        hardcoverAuthorId = ProviderIdHelper.Normalize("hc:" + resource.ForeignAuthorId, "hc");
                    }
                    else if (facadeContext.IsGoodreads)
                    {
                        goodreadsAuthorId = ProviderIdHelper.Normalize("gr:" + resource.ForeignAuthorId, "gr");
                    }
                }
                else if (ProviderIdValidator.TryNormalize(resource.ForeignAuthorId, out var normalizedProviderId, out var prefix, out _, out _))
                {
                    switch (prefix)
                    {
                        case "hc":
                            hardcoverAuthorId = ProviderIdHelper.Normalize(normalizedProviderId, "hc");
                            break;
                        case "gr":
                            goodreadsAuthorId = ProviderIdHelper.Normalize(normalizedProviderId, "gr");
                            break;
                        case "ol":
                            openLibraryAuthorId = ProviderIdHelper.Normalize(normalizedProviderId, "ol");
                            break;
                        case "gb":
                            googleBooksAuthorId = ProviderIdHelper.Normalize(normalizedProviderId, "gb");
                            break;
                        case "az":
                            audnexusAuthorId = ProviderIdHelper.Normalize(normalizedProviderId, "az");
                            break;
                    }
                }
            }

            var audiobookQualityProfileId = resource.AudiobookQualityProfileId;
            var ebookQualityProfileId = resource.EbookQualityProfileId;
            var audiobookRootFolderPath = resource.AudiobookRootFolderPath;
            var ebookRootFolderPath = resource.EbookRootFolderPath;

            // Seerr sends monitorNewItems="none" + addOptions.booksToMonitor=[...]
            // Map that to our explicit SpecificBook monitor mode.
            var addOptions = resource.AddOptions?.WithoutRetryState();
            NormalizeFacadeBooksToMonitor(addOptions, facadeContext);
            if (addOptions != null &&
                string.Equals(resource.MonitorNewItems, "none", StringComparison.OrdinalIgnoreCase) &&
                addOptions.BooksToMonitor?.Any() == true)
            {
                addOptions.Monitor = MonitorTypes.SpecificBook;
            }

            var useLegacyTags = facadeContext == null && mediaType == null && resource.AudiobookTags?.Count is not > 0 && resource.EbookTags?.Count is not > 0 && resource.Tags != null;
            var audiobookTags = useLegacyTags ? new HashSet<int>(resource.Tags) : resource.AudiobookTags;
            var ebookTags = useLegacyTags ? new HashSet<int>(resource.Tags) : resource.EbookTags;
            if (facadeContext?.MediaType == "audiobook")
            {
                audiobookTags = PreferFormatTags(audiobookTags, resource.Tags);
            }
            else if (facadeContext?.MediaType == "ebook")
            {
                ebookTags = PreferFormatTags(ebookTags, resource.Tags);
            }

            var audiobookMonitored = resource.AudiobookMonitored;
            var audiobookMonitorNewItems = resource.AudiobookMonitorNewItems;
            var ebookMonitored = resource.EbookMonitored;
            var ebookMonitorNewItems = resource.EbookMonitorNewItems;

            if (facadeContext?.MediaType == "audiobook")
            {
                audiobookMonitored = resource.Monitored;
                audiobookMonitorNewItems = ParseMonitorNewItems(resource.MonitorNewItems) ?? audiobookMonitorNewItems;
            }
            else if (facadeContext?.MediaType == "ebook")
            {
                ebookMonitored = resource.Monitored;
                ebookMonitorNewItems = ParseMonitorNewItems(resource.MonitorNewItems) ?? ebookMonitorNewItems;
            }

            var hasTagInput = resource.Tags != null || resource.AudiobookTags != null || resource.EbookTags != null;
            var author = new NzbDrone.Core.Books.Author
            {
                Id = resource.Id,
                // ForeignAuthorId is mapped to LocalAuthorId for backward compatibility
                TitleSlug = resource.TitleSlug,
                Name = resource.AuthorName,
                NameLastFirst = resource.AuthorNameLastFirst,
                SortName = resource.SortName,
                SortNameLastFirst = resource.SortNameLastFirst,
                Status = AuthorExtensions.GetLifeStatus(resource.Died),
                Overview = resource.Overview,
                Born = resource.Born,
                Died = resource.Died,
                Links = resource.Links ?? new List<Links>(),
                Images = resource.Images ?? new List<MediaCover>(),
                Genres = resource.Genres ?? new List<string>(),
                Ratings = resource.Ratings ?? new Ratings(),

                //AlternateTitles
                Path = resource.Path,
                AudiobookPath = resource.AudiobookFolder?.GetCleanPath(),
                EbookPath = resource.EbookFolder?.GetCleanPath(),
                AudiobookQualityProfileId = audiobookQualityProfileId,
                EbookQualityProfileId = ebookQualityProfileId,
                MetadataProfileId = resource.MetadataProfileId,
                AudiobookMetadataProfileId = resource.AudiobookMetadataProfileId,
                EbookMetadataProfileId = resource.EbookMetadataProfileId,

                Monitored = resource.Monitored,
                AudiobookMonitored = audiobookMonitored,
                AudiobookMonitorNewItems = audiobookMonitorNewItems,
                EbookMonitored = ebookMonitored,
                EbookMonitorNewItems = ebookMonitorNewItems,
                SyncMonitoredAcrossFormats = resource.SyncMonitoredAcrossFormats,

                CleanName = resource.CleanName,
                AudiobookRootFolderPath = audiobookRootFolderPath?.GetCleanPath(),
                EbookRootFolderPath = ebookRootFolderPath?.GetCleanPath(),

                AudiobookTags = audiobookTags,
                EbookTags = ebookTags,
                Added = resource.Added,
                AddOptions = addOptions,
                LastSelectedMediaType = resource.LastSelectedMediaType == null
                    ? null
                    : MediaTypeParameterParser.NormalizeOptional(resource.LastSelectedMediaType, allowAll: false),
                // Set provider IDs from ForeignAuthorId
                HardcoverAuthorId = hardcoverAuthorId,
                GoodreadsAuthorId = goodreadsAuthorId,
                OpenLibraryAuthorId = openLibraryAuthorId,
                GoogleBooksAuthorId = googleBooksAuthorId,
                AudnexusAuthorId = audnexusAuthorId
                // LocalAuthorId removed - using database ID directly
            };
            author.Tags = facadeContext != null && !hasTagInput ? null : author.GetCombinedTags();
            return author;
        }

        internal static void NormalizeFacadeBooksToMonitor(AddAuthorOptions addOptions, ReadarrFacadeContext facadeContext)
        {
            if (addOptions?.BooksToMonitor == null || facadeContext == null)
            {
                return;
            }

            addOptions.BooksToMonitor = addOptions.BooksToMonitor
                .Select(bookId => NormalizeFacadeBookProviderId(bookId, facadeContext))
                .ToList();
        }

        // Older clients echo empty format arrays beside their classic tag field.
        private static HashSet<int> PreferFormatTags(HashSet<int> formatTags, HashSet<int> classicTags) =>
            formatTags?.Count > 0 || classicTags == null ? formatTags : new HashSet<int>(classicTags);

        internal static void NormalizeLegacySingleFields(AuthorResource resource, ReadarrFacadeContext facadeContext, string mediaType = null)
        {
            if (resource == null)
            {
                return;
            }

            mediaType = MediaTypeParameterParser.ResolveWriteScope(mediaType, facadeContext?.MediaType);

            var audiobookLegacy = TranslateLegacyMediaMonitoring(
                resource.AudiobookMonitorExisting,
                resource.AudiobookMonitorFuture);
            resource.AudiobookMonitored ??= audiobookLegacy.Monitored;
            resource.AudiobookMonitorNewItems ??= audiobookLegacy.MonitorNewItems;
            resource.AudiobookMonitorExistingMode ??= audiobookLegacy.MonitorExistingMode;

            var ebookLegacy = TranslateLegacyMediaMonitoring(
                resource.EbookMonitorExisting,
                resource.EbookMonitorFuture);
            resource.EbookMonitored ??= ebookLegacy.Monitored;
            resource.EbookMonitorNewItems ??= ebookLegacy.MonitorNewItems;
            resource.EbookMonitorExistingMode ??= ebookLegacy.MonitorExistingMode;

            if (mediaType != null)
            {
                var facadeMonitorNewItems = ParseMonitorNewItems(resource.MonitorNewItems);
                if (mediaType == "audiobook")
                {
                    resource.AudiobookQualityProfileId ??= resource.QualityProfileId;
                    resource.AudiobookMetadataProfileId ??= resource.MetadataProfileId;
                    resource.AudiobookRootFolderPath ??= resource.RootFolderPath;
                    resource.AudiobookTags = PreferFormatTags(resource.AudiobookTags, resource.Tags);
                    resource.AudiobookMonitored = facadeContext != null ? resource.Monitored : resource.AudiobookMonitored ?? resource.Monitored;
                    resource.AudiobookMonitorNewItems = facadeMonitorNewItems ?? resource.AudiobookMonitorNewItems;
                }
                else if (mediaType == "ebook")
                {
                    resource.EbookQualityProfileId ??= resource.QualityProfileId;
                    resource.EbookMetadataProfileId ??= resource.MetadataProfileId;
                    resource.EbookRootFolderPath ??= resource.RootFolderPath;
                    resource.EbookTags = PreferFormatTags(resource.EbookTags, resource.Tags);
                    resource.EbookMonitored = facadeContext != null ? resource.Monitored : resource.EbookMonitored ?? resource.Monitored;
                    resource.EbookMonitorNewItems = facadeMonitorNewItems ?? resource.EbookMonitorNewItems;
                }

                NormalizeFacadeBooksToMonitor(resource.AddOptions, facadeContext);
                if (resource.AddOptions != null)
                {
                    var scope = MediaTypeParameterParser.ParseRequired(mediaType);
                    if (resource.AddOptions.MediaType.HasValue && resource.AddOptions.MediaType != scope)
                    {
                        throw new BadRequestException("addOptions.mediaType must agree with the requested mediaType.");
                    }
                    resource.AddOptions.MediaType = scope;
                }
                return;
            }

            var legacyMetadataProfileId = resource.AudiobookMetadataProfileId.HasValue || resource.EbookMetadataProfileId.HasValue
                ? null : resource.MetadataProfileId;
            var hasLegacySingleSettings = resource.QualityProfileId.HasValue ||
                                          legacyMetadataProfileId.HasValue ||
                                          !string.IsNullOrWhiteSpace(resource.RootFolderPath);
            if (!hasLegacySingleSettings)
            {
                return;
            }

            var targetAudiobook = HasAudiobookSpecificSettings(resource);
            var targetEbook = HasEbookSpecificSettings(resource);
            if (!targetAudiobook && !targetEbook)
            {
                return;
            }
            var monitorNewItems = ParseMonitorNewItems(resource.MonitorNewItems);

            if (targetAudiobook)
            {
                resource.AudiobookQualityProfileId ??= resource.QualityProfileId;
                resource.AudiobookMetadataProfileId ??= legacyMetadataProfileId;
                resource.AudiobookRootFolderPath ??= resource.RootFolderPath;
                resource.AudiobookMonitored ??= resource.Monitored;
                resource.AudiobookMonitorNewItems ??= monitorNewItems;
                if (resource.Tags != null)
                {
                    resource.AudiobookTags = PreferFormatTags(resource.AudiobookTags, resource.Tags);
                }
            }

            if (targetEbook)
            {
                resource.EbookQualityProfileId ??= resource.QualityProfileId;
                resource.EbookMetadataProfileId ??= legacyMetadataProfileId;
                resource.EbookRootFolderPath ??= resource.RootFolderPath;
                resource.EbookMonitored ??= resource.Monitored;
                resource.EbookMonitorNewItems ??= monitorNewItems;
                if (resource.Tags != null)
                {
                    resource.EbookTags = PreferFormatTags(resource.EbookTags, resource.Tags);
                }
            }
        }

        internal static bool HasAudiobookSpecificSettings(AuthorResource resource)
        {
            return resource != null && (resource.AudiobookQualityProfileId.HasValue ||
                   resource.AudiobookMetadataProfileId.HasValue ||
                   resource.AudiobookRootFolderPath.IsNotNullOrWhiteSpace() ||
                   resource.AudiobookMonitored.HasValue ||
                   resource.AudiobookMonitorExistingMode.HasValue ||
                   resource.AudiobookMonitorNewItems.HasValue ||
                   resource.AudiobookTags?.Count > 0);
        }

        internal static bool HasEbookSpecificSettings(AuthorResource resource)
        {
            return resource != null && (resource.EbookQualityProfileId.HasValue ||
                   resource.EbookMetadataProfileId.HasValue ||
                   resource.EbookRootFolderPath.IsNotNullOrWhiteSpace() ||
                   resource.EbookMonitored.HasValue ||
                   resource.EbookMonitorExistingMode.HasValue ||
                   resource.EbookMonitorNewItems.HasValue ||
                   resource.EbookTags?.Count > 0);
        }

        private static (bool? Monitored, NewItemMonitorTypes? MonitorNewItems, MonitorTypes? MonitorExistingMode) TranslateLegacyMediaMonitoring(
            int? monitorExisting,
            bool? monitorFuture)
        {
            if (!monitorExisting.HasValue && !monitorFuture.HasValue)
            {
                return (null, null, null);
            }

            bool? monitored = monitorExisting is 1 or 2 || monitorFuture == true
                ? true
                : monitorExisting == 0 ? false : null;
            NewItemMonitorTypes? monitorNewItems = monitorExisting == 1
                ? NewItemMonitorTypes.All
                : monitorFuture == true
                    ? NewItemMonitorTypes.New
                    : NewItemMonitorTypes.None;
            MonitorTypes? monitorExistingMode = monitorExisting switch
            {
                1 => MonitorTypes.All,
                0 or 2 => MonitorTypes.None,
                _ => null
            };

            return (monitored, monitorNewItems, monitorExistingMode);
        }

        private static string NormalizeFacadeBookProviderId(string bookId, ReadarrFacadeContext facadeContext)
        {
            if (string.IsNullOrWhiteSpace(bookId))
            {
                return bookId;
            }

            var trimmed = bookId.Trim();
            if (!long.TryParse(trimmed, out _))
            {
                return bookId;
            }

            if (facadeContext.IsHardcover)
            {
                return "hc:" + trimmed;
            }

            if (facadeContext.IsGoodreads)
            {
                return "gr:" + trimmed;
            }

            return bookId;
        }

        public static NzbDrone.Core.Books.Author ToModel(this AuthorResource resource, NzbDrone.Core.Books.Author author)
        {
            return resource.ToModel(author, null);
        }

        public static NzbDrone.Core.Books.Author ToModel(this AuthorResource resource, NzbDrone.Core.Books.Author author, ReadarrFacadeContext facadeContext, string mediaType = null)
        {
            mediaType = MediaTypeParameterParser.ResolveWriteScope(mediaType, facadeContext?.MediaType);
            var updatedAuthor = resource.ToModel(facadeContext, mediaType);
            if (mediaType != null)
            {
                PreserveStoredAuthorStateForScopedUpdate(resource, author, updatedAuthor, mediaType);
            }

            if (!resource.SyncMonitoredAcrossFormats.HasValue)
            {
                updatedAuthor.SyncMonitoredAcrossFormats = author.SyncMonitoredAcrossFormats;
            }
            author.ApplyChanges(updatedAuthor);
            return author;
        }

        private static void PreserveStoredAuthorStateForScopedUpdate(AuthorResource resource, NzbDrone.Core.Books.Author storedAuthor, NzbDrone.Core.Books.Author updatedAuthor, string mediaType)
        {
            if (resource.Path == null)
            {
                updatedAuthor.Path = storedAuthor.Path;
            }

            if (resource.AddOptions == null)
            {
                updatedAuthor.AddOptions = storedAuthor.AddOptions;
            }

            if (resource.LastSelectedMediaType == null)
            {
                updatedAuthor.LastSelectedMediaType = storedAuthor.LastSelectedMediaType;
            }

            if (mediaType == "audiobook")
            {
                PreserveEbookAuthorState(storedAuthor, updatedAuthor);

                if (!resource.QualityProfileId.HasValue && !resource.AudiobookQualityProfileId.HasValue)
                {
                    updatedAuthor.AudiobookQualityProfileId = storedAuthor.AudiobookQualityProfileId;
                }

                if (!resource.MetadataProfileId.HasValue && !resource.AudiobookMetadataProfileId.HasValue)
                {
                    updatedAuthor.AudiobookMetadataProfileId = storedAuthor.AudiobookMetadataProfileId;
                }

                if (resource.RootFolderPath == null && resource.AudiobookRootFolderPath == null)
                {
                    updatedAuthor.AudiobookRootFolderPath = storedAuthor.AudiobookRootFolderPath;
                }

                if (resource.Tags == null && resource.AudiobookTags == null)
                {
                    updatedAuthor.AudiobookTags = CloneTagsOrNull(storedAuthor.AudiobookTags);
                }

                if (resource.MonitorNewItems == null && !resource.AudiobookMonitorNewItems.HasValue)
                {
                    updatedAuthor.AudiobookMonitorNewItems = storedAuthor.AudiobookMonitorNewItems;
                }
            }
            else if (mediaType == "ebook")
            {
                PreserveAudiobookAuthorState(storedAuthor, updatedAuthor);

                if (!resource.QualityProfileId.HasValue && !resource.EbookQualityProfileId.HasValue)
                {
                    updatedAuthor.EbookQualityProfileId = storedAuthor.EbookQualityProfileId;
                }

                if (!resource.MetadataProfileId.HasValue && !resource.EbookMetadataProfileId.HasValue)
                {
                    updatedAuthor.EbookMetadataProfileId = storedAuthor.EbookMetadataProfileId;
                }

                if (resource.RootFolderPath == null && resource.EbookRootFolderPath == null)
                {
                    updatedAuthor.EbookRootFolderPath = storedAuthor.EbookRootFolderPath;
                }

                if (resource.Tags == null && resource.EbookTags == null)
                {
                    updatedAuthor.EbookTags = CloneTagsOrNull(storedAuthor.EbookTags);
                }

                if (resource.MonitorNewItems == null && !resource.EbookMonitorNewItems.HasValue)
                {
                    updatedAuthor.EbookMonitorNewItems = storedAuthor.EbookMonitorNewItems;
                }
            }

            updatedAuthor.Tags = updatedAuthor.GetCombinedTags();
        }

        private static void PreserveAudiobookAuthorState(NzbDrone.Core.Books.Author storedAuthor, NzbDrone.Core.Books.Author updatedAuthor)
        {
            updatedAuthor.AudiobookQualityProfileId = storedAuthor.AudiobookQualityProfileId;
            updatedAuthor.AudiobookMetadataProfileId = storedAuthor.AudiobookMetadataProfileId;
            updatedAuthor.AudiobookRootFolderPath = storedAuthor.AudiobookRootFolderPath;
            updatedAuthor.AudiobookMonitored = storedAuthor.AudiobookMonitored;
            updatedAuthor.AudiobookMonitorNewItems = storedAuthor.AudiobookMonitorNewItems;
            updatedAuthor.AudiobookTags = CloneTagsOrNull(storedAuthor.AudiobookTags);
        }

        private static void PreserveEbookAuthorState(NzbDrone.Core.Books.Author storedAuthor, NzbDrone.Core.Books.Author updatedAuthor)
        {
            updatedAuthor.EbookQualityProfileId = storedAuthor.EbookQualityProfileId;
            updatedAuthor.EbookMetadataProfileId = storedAuthor.EbookMetadataProfileId;
            updatedAuthor.EbookRootFolderPath = storedAuthor.EbookRootFolderPath;
            updatedAuthor.EbookMonitored = storedAuthor.EbookMonitored;
            updatedAuthor.EbookMonitorNewItems = storedAuthor.EbookMonitorNewItems;
            updatedAuthor.EbookTags = CloneTagsOrNull(storedAuthor.EbookTags);
        }

        private static HashSet<int> CloneTagsOrNull(HashSet<int> tags)
        {
            return tags != null ? new HashSet<int>(tags) : null;
        }

        public static List<AuthorResource> ToResource(this IEnumerable<NzbDrone.Core.Books.Author> author)
        {
            return author.Select(ToResource).ToList();
        }

        public static List<AuthorResource> ToResource(this IEnumerable<NzbDrone.Core.Books.Author> author, ReadarrFacadeContext facadeContext)
        {
            var resources = author.Select(model => model.ToResource(facadeContext)).ToList();
            WarnFacadeIdentityGaps(resources, facadeContext, "author response");
            return resources;
        }

        public static void WarnFacadeIdentityGaps(IEnumerable<AuthorResource> resources, ReadarrFacadeContext facadeContext, string source)
        {
            if (facadeContext == null)
            {
                return;
            }

            var missingCount = resources?.Count(resource => resource != null && string.IsNullOrWhiteSpace(resource.ForeignAuthorId)) ?? 0;
            if (missingCount == 0)
            {
                return;
            }

            Logger.Warn("[ReadarrFacade] Emitted {0} author resource(s) without {1} identity from {2}. Compatibility ID left blank instead of falling back across providers.",
                missingCount,
                facadeContext.Dialect,
                source ?? "author response");
        }

        public static List<NzbDrone.Core.Books.Author> ToModel(this IEnumerable<AuthorResource> resources)
        {
            return resources.Select(ToModel).ToList();
        }
    }
}
