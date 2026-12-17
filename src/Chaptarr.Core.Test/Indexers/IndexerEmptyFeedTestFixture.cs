using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Newznab;
using NzbDrone.Core.Indexers.Torznab;
using NzbDrone.Core.Validation;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Indexers
{
    [TestFixture(false)]
    [TestFixture(true)]
    public class IndexerEmptyFeedTestFixture
    {
        private readonly bool _torrent;
        public IndexerEmptyFeedTestFixture(bool torrent) { _torrent = torrent; }

        [Test]
        public void empty_recent_feed_is_a_warning_so_a_forced_save_can_add_the_indexer()
        {
            var ns = _torrent ? "http://torznab.com/schemas/2015/feed" : "http://www.newznab.com/DTD/2010/feeds/attributes/";
            var feed = $"""
                <rss version="2.0" xmlns:newznab="{ns}">
                <channel><title>Fixture</title></channel></rss>
                """;
            var http = Proxy<IIndexerHttpClient>((_, args) =>
            {
                var request = (HttpRequest)args[0];
                return Task.FromResult(new HttpResponse(request, new HttpHeader { ContentType = "application/rss+xml" }, feed, HttpStatusCode.OK));
            });
            var factory = Proxy<IIndexerHttpClientFactory>((_, _) => http);
            var capabilities = Proxy<INewznabCapabilitiesProvider>((_, _) => new NewznabCapabilities());
            IIndexer indexer = _torrent
                ? new Torznab(capabilities, factory, null, null, null, new CacheManager(), LogManager.GetCurrentClassLogger())
                : new Newznab(capabilities, factory, null, null, null, new CacheManager(), LogManager.GetCurrentClassLogger());
            NewznabSettings settings = _torrent ? new TorznabSettings() : new NewznabSettings();
            settings.BaseUrl = "https://indexer.example";
            settings.ApiKey = "fixture-key";
            indexer.Definition = new IndexerDefinition { Id = 1, Name = "Fixture", Settings = settings };

            var result = new NzbDroneValidationResult(indexer.Test().Errors);

            Assert.That(result.IsValid, Is.True, string.Join("; ", result.Errors));
            Assert.That(result.HasWarnings, Is.True);
            Assert.That(result.Warnings.Single().ErrorMessage, Does.Contain("no results in the configured categories"));

            // A warning-only test must not be recorded as an indexer failure (which would start backoff).
            Assert.That(IndexerFactory.PassedTest(indexer.Test()), Is.True);
        }

        [Test]
        public void a_test_with_an_error_is_still_a_failure()
        {
            var result = new FluentValidation.Results.ValidationResult(new[]
            {
                new NzbDroneValidationFailure(string.Empty, "warning") { IsWarning = true },
                new FluentValidation.Results.ValidationFailure(string.Empty, "error")
            });

            Assert.That(IndexerFactory.PassedTest(result), Is.False);
            Assert.That(IndexerFactory.PassedTest(null), Is.True);
        }
    }
}
