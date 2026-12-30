using System;
using System.Collections.Generic;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NUnit.Framework;
using Chaptarr.Core.Test;
using Chaptarr.Api.V1.Author;
using Chaptarr.Api.V1.Books;
using NzbDrone.Core.Books;
using NzbDrone.Core.Validation;

namespace Chaptarr.Core.Test.Api
{
    [TestFixture]
    public class BookControllerPostValidationFixture
    {
        private sealed class StubAuthorService : IAuthorService
        {
            private readonly Func<int, Author> _getAuthor;
            private readonly Func<string, string, Author> _findByProviderId;

            public StubAuthorService(Func<int, Author> getAuthor, Func<string, string, Author> findByProviderId)
            {
                _getAuthor = getAuthor;
                _findByProviderId = findByProviderId;
            }

            public Author FindByProviderId(string provider, string providerId) => _findByProviderId?.Invoke(provider, providerId);

            public Author GetAuthor(int authorId) => _getAuthor?.Invoke(authorId);
            public List<Author> GetExistingAuthors(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public List<Author> GetAuthors(IEnumerable<int> authorIds) => throw new NotImplementedException();
            public Author AddAuthor(Author newAuthor, bool doRefresh) => throw new NotImplementedException();
            public List<Author> AddAuthors(List<Author> newAuthors, bool doRefresh) => throw new NotImplementedException();
            public Author FindByName(string title) => throw new NotImplementedException();
            public List<Author> GetCandidates(string title) => throw new NotImplementedException();
            public List<Author> GetReportCandidates(string reportTitle) => throw new NotImplementedException();
            public void DeleteAuthor(int authorId, bool deleteFiles, bool addImportListExclusion = false) => throw new NotImplementedException();
            public void DeleteAuthors(List<int> authorIds, bool deleteFiles, bool addImportListExclusion = false, BookMediaType? mediaType = null, bool applyToBothFormats = false, bool deleteOtherAuthorsFiles = false) => throw new NotImplementedException();
            public List<Author> GetAllAuthors(bool bypassCache = false) => throw new NotImplementedException();
            public Dictionary<int, List<int>> GetAllAuthorTags() => throw new NotImplementedException();
            public List<Author> AllForTag(int tagId) => throw new NotImplementedException();
            public Author UpdateAuthor(Author author, System.Action<System.Data.IDbConnection, System.Data.IDbTransaction> beforeSave) => throw new System.NotSupportedException();
            public Author UpdateAuthor(Author author) => throw new NotImplementedException();
            public Author UpdateAuthorProgressiveSettings(Author author, int? audiobookQualityProfileId, int? audiobookMetadataProfileId, int? audiobookMonitorExisting, bool? audiobookMonitorFuture, int? ebookQualityProfileId, int? ebookMetadataProfileId, int? ebookMonitorExisting, bool? ebookMonitorFuture, string rootFolderPath) => throw new NotImplementedException();
            public List<Author> UpdateAuthors(List<Author> authors, bool useExistingRelativeFolder) => throw new NotImplementedException();
            public List<KeyValuePair<int, string>> AllAuthorPaths() => throw new NotImplementedException();
            public bool AuthorPathExists(string folder) => throw new NotImplementedException();
            public void SetAddOptions(Author author) => throw new NotImplementedException();
            public void SetMediaTypeMonitoring(int authorId, string mediaType, bool monitored) => throw new NotImplementedException();
            public long GetAuthorSizeForMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public void UpdateLastSelectedMediaType(int authorId, string mediaType) => throw new NotImplementedException();
            public List<Book> GetAuthorBooksFromCache(int authorId) => throw new NotImplementedException();
            public List<int> GetAuthorIdsByMetadataProfileId(int metadataProfileId) => throw new NotImplementedException();
            public void ClearAuthorCache() => throw new NotImplementedException();
        }

        private sealed class TestableBookController : Chaptarr.Api.V1.Books.BookController
        {
            public TestableBookController(IAuthorService authorService, MetadataProfileExistsValidator metadataProfileExistsValidator, Logger logger)
                : base(authorService: authorService,
                    bookService: null,
                    addBookService: null,
                    editionService: null,
                    editionSelector: null,
                    seriesBookLinkService: null,
                    authorStatisticsService: null,
                    mediaFileService: null,
                    coverMapper: null,
                    upgradableSpecification: null,
                    signalRBroadcaster: null,
                    commandQueueManager: null,
                    eventAggregator: null,
                    rootFolderService: null,
                    qualityProfileExistsValidator: new QualityProfileExistsValidator(new TestQualityProfileService()),
                    metadataProfileExistsValidator: metadataProfileExistsValidator ?? new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                    logger: logger)
            {
            }

            public ValidationResult ValidatePost(BookResource resource)
            {
                return PostValidator.Validate(resource);
            }
        }

        [Test]
        public void should_allow_existing_author_without_quality_profiles()
        {
            var controller = new TestableBookController(
                new StubAuthorService(authorId => authorId == 123 ? new Author { Id = 123 } : null, (_, _) => null),
                new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                LogManager.GetCurrentClassLogger());

            var resource = new BookResource
            {
                Author = new AuthorResource
                {
                    Id = 123,
                    ForeignAuthorId = "hc:191785"
                }
            };

            var result = controller.ValidatePost(resource);

            Assert.That(result.IsValid, Is.True, () => string.Join(Environment.NewLine, result.Errors));
        }

        [Test]
        public void should_allow_author_matched_by_foreign_id_without_quality_profiles()
        {
            var controller = new TestableBookController(
                new StubAuthorService(getAuthor: null, findByProviderId: (provider, providerId) => provider == "hc" && providerId == "191785" ? new Author { Id = 123 } : null),
                new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                LogManager.GetCurrentClassLogger());

            var resource = new BookResource
            {
                Author = new AuthorResource
                {
                    Id = 0,
                    ForeignAuthorId = "hc:191785"
                }
            };

            var result = controller.ValidatePost(resource);

            Assert.That(result.IsValid, Is.True, () => string.Join(Environment.NewLine, result.Errors));
        }

        [Test]
        public void should_reject_new_author_without_quality_profiles()
        {
            var controller = new TestableBookController(
                new StubAuthorService(getAuthor: null, findByProviderId: (_, _) => null),
                new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                LogManager.GetCurrentClassLogger());

            var resource = new BookResource
            {
                Author = new AuthorResource
                {
                    Id = 0,
                    ForeignAuthorId = "hc:999999"
                }
            };

            var result = controller.ValidatePost(resource);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Errors, Has.Some.Matches<ValidationFailure>(f => f.ErrorMessage == "At least one quality profile must be selected"));
        }

        [Test]
        public void should_allow_author_id_without_author_object()
        {
            var controller = new TestableBookController(
                new StubAuthorService(authorId => authorId == 381 ? new Author { Id = 381 } : null, (_, _) => null),
                new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                LogManager.GetCurrentClassLogger());

            var resource = new BookResource
            {
                ForeignBookId = "gr:257368895",
                AuthorId = 381,
                Author = null
            };

            ValidationResult result = null;
            Assert.DoesNotThrow(() => result = controller.ValidatePost(resource));
            Assert.That(result.IsValid, Is.True, () => string.Join(Environment.NewLine, result.Errors));
        }

        [TestCase(null)]
        [TestCase("gr")]
        [TestCase("hc")]
        public void author_id_reference_keeps_native_provider_id_behind_any_facade(string dialect)
        {
            // Only a Hardcover id: the /readarr/gr projection would blank it.
            var author = new Author { Id = 381, Name = "Pierce Brown", HardcoverAuthorId = "hc:123" };
            var facade = dialect == null ? null : new Chaptarr.Http.Middleware.ReadarrFacadeContext(dialect, "ebook", $"/readarr/{dialect}/ebook");

            var reference = BookController.BuildAuthorReference(author, facade);

            Assert.That(reference.Id, Is.EqualTo(381));
            Assert.That(reference.ForeignAuthorId, Is.EqualTo("hc:123"));
        }

        [Test]
        public void resolved_local_author_skips_provider_id_disambiguation()
        {
            // hc:123 may also be another author's alias; the local id already names the author.
            var author = new AuthorResource { Id = 381, ForeignAuthorId = "hc:123" };

            Assert.That(BookController.AuthorProviderIdToDisambiguate(author, resolvesToLocalAuthor: true, null), Is.Null);
            Assert.That(BookController.AuthorProviderIdToDisambiguate(author, resolvesToLocalAuthor: false, null), Is.EqualTo("hc:123"));
        }

        [Test]
        public void resolved_local_author_carries_its_own_provider_id_into_the_add()
        {
            // hc:123 is also author 382's canonical id; the add must keep following local author 381.
            var request = new AuthorResource { Id = 381, ForeignAuthorId = "hc:123" };
            var local = new Author { Id = 381, Name = "Local", HardcoverAuthorId = "hc:999" };

            BookController.CarryResolvedLocalAuthorIdentity(request, local, null);

            Assert.That(request.Id, Is.EqualTo(381));
            Assert.That(request.ForeignAuthorId, Is.EqualTo(NzbDrone.Core.Books.AuthorIdentity.GetPreferredProviderId(local)));
            Assert.That(request.ForeignAuthorId, Is.Not.EqualTo("hc:123"));

            // A supplied id that is the local author's own is kept, and a Google Books id is not
            // chosen over one the add flow can import from.
            var localWithGb = new Author { Id = 381, Name = "Local", GoogleBooksAuthorId = "gb:ABC123", AudnexusAuthorId = "az:B000TEST01" };
            var ownAz = new AuthorResource { Id = 381, ForeignAuthorId = "az:B000TEST01" };
            BookController.CarryResolvedLocalAuthorIdentity(ownAz, localWithGb, null);
            Assert.That(ownAz.ForeignAuthorId, Is.EqualTo("az:B000TEST01"));

            var aliasForGb = new AuthorResource { Id = 381, ForeignAuthorId = "hc:123" };
            BookController.CarryResolvedLocalAuthorIdentity(aliasForGb, localWithGb, null);
            Assert.That(aliasForGb.ForeignAuthorId, Does.StartWith("az:"));

            // A stored remote token is not the author's own canonical id, so it is replaced.
            var withRemote = new Author { Id = 381, Name = "Local", HardcoverAuthorId = "hc:999", RemoteProviderIds = new HashSet<string> { "hc:123" } };
            var remoteAlias = new AuthorResource { Id = 381, ForeignAuthorId = "hc:123" };
            BookController.CarryResolvedLocalAuthorIdentity(remoteAlias, withRemote, null);
            Assert.That(remoteAlias.ForeignAuthorId, Is.EqualTo("hc:999"));

            var unresolved = new AuthorResource { Id = 0, ForeignAuthorId = "hc:123" };
            BookController.CarryResolvedLocalAuthorIdentity(unresolved, null, null);
            Assert.That(unresolved.ForeignAuthorId, Is.EqualTo("hc:123"));
        }

        [Test]
        public void should_reject_unknown_author_id_without_author_object()
        {
            var controller = new TestableBookController(
                new StubAuthorService(authorId => throw new NzbDrone.Core.Datastore.ModelNotFoundException(typeof(Author), authorId), (_, _) => null),
                new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                LogManager.GetCurrentClassLogger());

            var resource = new BookResource
            {
                ForeignBookId = "gr:257368895",
                AuthorId = 999,
                Author = null
            };

            ValidationResult result = null;
            Assert.DoesNotThrow(() => result = controller.ValidatePost(resource));
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Errors, Has.Some.Matches<ValidationFailure>(f => f.PropertyName == "AuthorId"));
        }

        [Test]
        public void should_reject_missing_author_and_author_id_without_throwing()
        {
            var controller = new TestableBookController(
                new StubAuthorService(getAuthor: null, findByProviderId: (_, _) => null),
                new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                LogManager.GetCurrentClassLogger());

            var resource = new BookResource
            {
                ForeignBookId = "gr:257368895"
            };

            ValidationResult result = null;
            Assert.DoesNotThrow(() => result = controller.ValidatePost(resource));
            Assert.That(result.IsValid, Is.False);
        }

        [TestCase("30643037")]
        [TestCase("B000TEST01")]
        public void should_reject_native_book_import_with_bare_foreign_edition_id(string foreignEditionId)
        {
            var controller = new TestableBookController(
                new StubAuthorService(getAuthor: null, findByProviderId: (_, _) => null),
                new MetadataProfileExistsValidator(new TestMetadataProfileService()),
                LogManager.GetCurrentClassLogger())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            var resource = new BookImportResource
            {
                ForeignBookId = "hc:2514970",
                ForeignAuthorId = "hc:149559",
                ForeignEditionId = foreignEditionId,
                MediaType = "ebook"
            };

            var ex = Assert.ThrowsAsync<ValidationException>(async () => await controller.ImportBook(resource));

            Assert.That(ex.Errors, Has.Some.Matches<ValidationFailure>(failure =>
                failure.PropertyName == "ForeignEditionId" &&
                failure.ErrorMessage.Contains("provider prefix")));
        }
    }
}
