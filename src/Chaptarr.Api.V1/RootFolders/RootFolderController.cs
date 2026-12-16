using System;
using System.Collections.Generic;
using System.Linq;
using Chaptarr.Http;
using Chaptarr.Http.REST;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Calibre;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Localization;
using NzbDrone.Core.Profiles.Metadata;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Validation;
using NzbDrone.Core.Validation.Paths;
using NzbDrone.Http.REST.Attributes;
using NzbDrone.SignalR;

namespace Chaptarr.Api.V1.RootFolders
{
    [V1ApiController]
    public class RootFolderController : RestControllerWithSignalR<RootFolderResource, RootFolder>
    {
        private readonly IRootFolderService _rootFolderService;
        private readonly IRootFolderScanService _rootFolderScanService;
        private readonly IAuthorService _authorService;
        private readonly ICalibreProxy _calibreProxy;
        private readonly IConfigService _configService;
        private readonly ILocalizationService _localizationService;

        public RootFolderController(IRootFolderService rootFolderService,
                                IRootFolderScanService rootFolderScanService,
                                IAuthorService authorService,
                                ICalibreProxy calibreProxy,
                                IConfigService configService,
                                ILocalizationService localizationService,
                                IBroadcastSignalRMessage signalRBroadcaster,
                                RecycleBinValidator recycleBinValidator,
                                RootFolderValidator rootFolderValidator,
                                PathExistsValidator pathExistsValidator,
                                MappedNetworkDriveValidator mappedNetworkDriveValidator,
                                StartupFolderValidator startupFolderValidator,
                                SystemFolderValidator systemFolderValidator,
                                FolderWritableValidator folderWritableValidator,
                                FolderReadableValidator folderReadableValidator,
                                QualityProfileExistsValidator qualityProfileExistsValidator,
                                MetadataProfileExistsValidator metadataProfileExistsValidator)
            : base(signalRBroadcaster)
        {
            _rootFolderService = rootFolderService;
            _rootFolderScanService = rootFolderScanService;
            _authorService = authorService;
            _calibreProxy = calibreProxy;
            _configService = configService;
            _localizationService = localizationService;

            SharedValidator.RuleFor(c => c.FolderType)
                .Must(value => Enum.IsDefined(typeof(FolderType), value))
                .WithMessage("Invalid folder type. Valid values are 0 (Mixed), 1 (Audiobook), 2 (Ebook)");

            SharedValidator.RuleFor(c => c.Path)
                .Cascade(CascadeMode.Stop)
                .IsValidPath()
                .SetValidator(mappedNetworkDriveValidator)
                .SetValidator(startupFolderValidator)
                .SetValidator(recycleBinValidator)
                .SetValidator(pathExistsValidator)
                .SetValidator(systemFolderValidator)
                .SetValidator(folderReadableValidator)
                .SetValidator(folderWritableValidator).WithErrorCode("RootFolderNotWritable");

            PostValidator.RuleFor(c => c.Path)
                .SetValidator(rootFolderValidator);

            AddMediaSettingsValidation(BookMediaType.Audiobook, qualityProfileExistsValidator, metadataProfileExistsValidator);
            AddMediaSettingsValidation(BookMediaType.Ebook, qualityProfileExistsValidator, metadataProfileExistsValidator);

            SharedValidator.RuleFor(c => c)
                .Must(x => CalibreLibraryOnlyUsedOnce(CalibreLibraryIdentity.GetKey(x.UseSsl, x.Host, x.Port, x.UrlBase, x.Library), x.Id))
                .When(x => x.IsCalibreLibrary)
                .WithMessage("Calibre library is already configured as a root folder");

            SharedValidator.RuleFor(c => c.Name)
                .NotEmpty();

            SharedValidator.RuleFor(c => c.Host).ValidHost().When(x => x.IsCalibreLibrary);
            SharedValidator.RuleFor(c => c.Port).InclusiveBetween(1, 65535).When(x => x.IsCalibreLibrary);
            SharedValidator.RuleFor(c => c.UrlBase).ValidUrlBase().When(c => c.UrlBase.IsNotNullOrWhiteSpace());
            SharedValidator.RuleFor(c => c.Username).NotEmpty().When(c => c.IsCalibreLibrary && !string.IsNullOrWhiteSpace(c.Password));
            PostValidator.RuleFor(c => c.Password).NotEmpty().When(c => c.IsCalibreLibrary && !string.IsNullOrWhiteSpace(c.Username));

            SharedValidator.RuleFor(c => c.OutputFormat).Must(x => x.Split(',').All(y => Enum.TryParse<CalibreFormat>(y, true, out _))).When(x => x.OutputFormat.IsNotNullOrWhiteSpace()).WithMessage("Invalid output formats");
            SharedValidator.RuleFor(c => c.OutputProfile).IsEnumName(typeof(CalibreProfile));
        }

        private RootFolder _storedRootForValidation;

        private RootFolder GetStoredRoot(RootFolderResource resource)
        {
            if (HttpContext?.Request.Method != "PUT" || resource.Id <= 0) return null;
            if (_storedRootForValidation?.Id != resource.Id) _storedRootForValidation = _rootFolderService.Get(resource.Id);
            return _storedRootForValidation;
        }

        private void AddMediaSettingsValidation(
            BookMediaType mediaType,
            QualityProfileExistsValidator qualityProfileExistsValidator,
            MetadataProfileExistsValidator metadataProfileExistsValidator)
        {
            var mediaLabel = mediaType == BookMediaType.Audiobook ? "audiobook" : "ebook";

            // Every supported format needs usable profiles on both create and edit.
            SharedValidator.RuleFor(resource => RootFolderResourceMapper.GetQualityProfileId(resource, mediaType))
                .Cascade(CascadeMode.Stop)
                .NotNull()
                .WithMessage($"An {mediaLabel} quality profile is required")
                .GreaterThan(0)
                .WithMessage($"A valid {mediaLabel} quality profile is required")
                .SetValidator(qualityProfileExistsValidator.ForType(mediaType == BookMediaType.Audiobook ? ProfileType.Audiobook : ProfileType.Ebook,
                    value => mediaType == BookMediaType.Audiobook
                        ? GetStoredRoot((RootFolderResource)value)?.GetAudiobookSettings()?.QualityProfileId
                        : GetStoredRoot((RootFolderResource)value)?.GetEbookSettings()?.QualityProfileId))
                .When(resource => RequiresMediaSettings(resource, mediaType))
                .WithName($"{mediaLabel}QualityProfileId");

            SharedValidator.RuleFor(resource => RootFolderResourceMapper.GetMetadataProfileId(resource, mediaType))
                .Cascade(CascadeMode.Stop)
                .NotNull()
                .WithMessage($"An {mediaLabel} metadata profile is required")
                .GreaterThan(0)
                .WithMessage($"A valid {mediaLabel} metadata profile is required")
                .SetValidator(metadataProfileExistsValidator.ForType(mediaType == BookMediaType.Audiobook ? MetadataProfileType.Audiobook : MetadataProfileType.Ebook,
                    value => mediaType == BookMediaType.Audiobook
                        ? GetStoredRoot((RootFolderResource)value)?.GetAudiobookSettings()?.MetadataProfileId
                        : GetStoredRoot((RootFolderResource)value)?.GetEbookSettings()?.MetadataProfileId))
                .When(resource => RequiresMediaSettings(resource, mediaType))
                .WithName($"{mediaLabel}MetadataProfileId");
        }

        private static bool RequiresMediaSettings(RootFolderResource resource, BookMediaType mediaType)
        {
            if (resource == null)
            {
                return false;
            }

            if (!Enum.IsDefined(typeof(FolderType), resource.FolderType))
            {
                return false;
            }

            var folderType = (FolderType)resource.FolderType;
            if (folderType == FolderType.Audiobook)
            {
                return mediaType == BookMediaType.Audiobook;
            }

            if (folderType == FolderType.Ebook)
            {
                return mediaType == BookMediaType.Ebook;
            }

            return folderType == FolderType.Mixed;
        }

        private bool CalibreLibraryOnlyUsedOnce(string newUri, int rootFolderId)
        {
            return newUri == null || !_rootFolderService.All().Exists(x => x.Id != rootFolderId &&
                                                    x.CalibreSettings != null &&
                                                    CalibreLibraryIdentity.GetKey(x.CalibreSettings) == newUri);
        }

        private void TestCalibreLibrary(RootFolder model)
        {
            _calibreProxy.Test(model.CalibreSettings);
            // Test resolves a blank library to the server's default before it can be persisted.
            if (!CalibreLibraryOnlyUsedOnce(CalibreLibraryIdentity.GetKey(model.CalibreSettings), model.Id))
            {
                throw new ValidationException(new[]
                {
                    new FluentValidation.Results.ValidationFailure("Library", "Calibre library is already configured as a root folder")
                });
            }
        }

        protected override RootFolderResource GetResourceById(int id)
        {
            var rootFolders = _rootFolderService.All();
            var model = _rootFolderService.Get(id);
            var authors = _authorService.GetAllAuthors(bypassCache: true);

            return model.ToResource(
                rootFolders,
                _configService.DefaultAudiobookRootFolderPath,
                _configService.DefaultEbookRootFolderPath,
                AnyAuthorAssignedToPath(model.Path, authors));
        }

        private static bool AnyAuthorAssignedToPath(string path, IEnumerable<NzbDrone.Core.Books.Author> authors)
        {
            return authors.Any(author =>
                author.AudiobookRootFolderPath.PathEquals(path) ||
                author.EbookRootFolderPath.PathEquals(path));
        }

        [RestPostById]
        public ActionResult<RootFolderResource> CreateRootFolder([FromBody] RootFolderResource rootFolderResource)
        {
            var model = rootFolderResource.ToModel();

            if (model.IsCalibreLibrary)
            {
                TestCalibreLibrary(model);
            }

            return Created(_rootFolderService.Add(model).Id);
        }

        [RestPutById]
        public ActionResult<RootFolderResource> UpdateRootFolder([FromBody] RootFolderResource rootFolderResource)
        {
            var model = rootFolderResource.ToModel();

            var existingRootFolder = _rootFolderService.Get(model.Id);

            if (existingRootFolder.Path.PathNotEquals(model.Path))
            {
                throw new BadRequestException("Cannot edit root folder path");
            }

            // Preserve the stored path value even if the incoming path is semantically equivalent
            // (e.g. trailing slash/casing differences), since path edits are not supported here.
            model.Path = existingRootFolder.Path;

            // A single-media root becoming Mixed only widens what the existing assignments may contain.
            // Every other type change can invalidate an assigned media path and remains fail-closed.
            if (existingRootFolder.FolderType != model.FolderType &&
                model.FolderType != FolderType.Mixed)
            {
                var hasAssignedAuthors = AnyAuthorAssignedToPath(
                    existingRootFolder.Path,
                    _authorService.GetAllAuthors(bypassCache: true));

                if (hasAssignedAuthors)
                {
                    throw new BadRequestException(_localizationService.GetLocalizedString("RootFolderTypeChangeAssignedMessage"));
                }
            }

            if (model.IsCalibreLibrary)
            {
                if (model.CalibreSettings != null &&
                    string.IsNullOrWhiteSpace(rootFolderResource.Password) &&
                    existingRootFolder.CalibreSettings != null &&
                    (!string.IsNullOrWhiteSpace(model.CalibreSettings.Username) ||
                     string.IsNullOrWhiteSpace(existingRootFolder.CalibreSettings.Username)))
                {
                    model.CalibreSettings.Password = existingRootFolder.CalibreSettings.Password;
                }

                if (!existingRootFolder.IsCalibreLibrary ||
                    !JToken.DeepEquals(JToken.Parse(existingRootFolder.CalibreSettings.ToJson()), JToken.Parse(model.CalibreSettings.ToJson())))
                {
                    TestCalibreLibrary(model);
                }
            }

            _rootFolderService.Update(model);

            return Accepted(model.Id);
        }

        [HttpGet]
        public List<RootFolderResource> GetRootFolders([FromQuery] string mediaType = null)
        {
            var allRootFolders = _rootFolderService.AllWithSpaceStats();
            var rootFolders = RootFolderMediaTypeFilter.Filter(allRootFolders, mediaType);
            var authors = _authorService.GetAllAuthors(bypassCache: true);

            return rootFolders.ToResource(
                allRootFolders,
                _configService.DefaultAudiobookRootFolderPath,
                _configService.DefaultEbookRootFolderPath,
                folder => AnyAuthorAssignedToPath(folder.Path, authors));
        }

        [RestDeleteById]
        public void DeleteFolder(int id)
        {
            _rootFolderService.Remove(id);
        }

        [HttpPost("{id}/link-author")]
        public ActionResult<AuthorPathUpdateResource> LinkAuthorToFolder(int id, [FromBody] LinkAuthorRequest request)
        {
            var rootFolder = _rootFolderService.Get(id);
            if (rootFolder == null)
            {
                return NotFound();
            }

            var result = _rootFolderScanService.LinkAuthorToFolder(
                _authorService.GetAuthor(request.AuthorId),
                rootFolder,
                request.FolderPath);

            if (result == null)
            {
                return BadRequest("Failed to link author to folder");
            }

            return Ok(result.ToResource());
        }
    }

    public class LinkAuthorRequest
    {
        public int AuthorId { get; set; }
        public string FolderPath { get; set; }
    }
}
