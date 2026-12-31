using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Newznab;
using NzbDrone.Core.Indexers.Torznab;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Indexers
{
    [TestFixture]
    public class IndexerRequestTimeoutFixture
    {
        private static readonly TimeSpan FlareSolverrLimit = TimeSpan.FromSeconds(120);

        private static Torznab CreateIndexer(List<HttpRequest> requests)
        {
            const string feed = "<rss version=\"2.0\"><channel><title>Fixture</title></channel></rss>";
            var http = Proxy<IIndexerHttpClient>((_, args) =>
            {
                var request = (HttpRequest)args[0];
                requests.Add(request);
                return Task.FromResult(new HttpResponse(request, new HttpHeader { ContentType = "application/rss+xml" }, feed, HttpStatusCode.OK));
            });
            var factory = Proxy<IIndexerHttpClientFactory>((_, _) => http);
            var capabilities = Proxy<INewznabCapabilitiesProvider>((_, _) => new NewznabCapabilities());

            return new Torznab(capabilities, factory, null, null, null, new CacheManager(), LogManager.GetCurrentClassLogger())
            {
                Definition = new IndexerDefinition
                {
                    Id = 1,
                    Name = "Fixture",
                    Settings = new TorznabSettings { BaseUrl = "https://indexer.example", ApiKey = "fixture-key" }
                }
            };
        }

        [Test]
        public void feed_requests_should_outlast_a_flaresolverr_challenge()
        {
            var requests = new List<HttpRequest>();

            CreateIndexer(requests).Test();

            Assert.That(requests, Is.Not.Empty);
            Assert.That(requests, Has.All.Property(nameof(HttpRequest.RequestTimeout)).GreaterThan(FlareSolverrLimit));
        }

        [Test]
        public async Task download_requests_should_outlast_a_flaresolverr_challenge()
        {
            var requests = new List<HttpRequest>();

            await CreateIndexer(requests).ExecuteDownloadRequestAsync(new HttpRequest("https://indexer.example/dl/1"));

            Assert.That(requests, Has.Count.EqualTo(1));
            Assert.That(requests[0].RequestTimeout, Is.GreaterThan(FlareSolverrLimit));
        }

        [Test]
        public async Task an_explicit_timeout_should_be_kept()
        {
            var requests = new List<HttpRequest>();
            var request = new HttpRequest("https://indexer.example/dl/1") { RequestTimeout = TimeSpan.FromSeconds(15) };

            await CreateIndexer(requests).ExecuteDownloadRequestAsync(request);

            Assert.That(requests[0].RequestTimeout, Is.EqualTo(TimeSpan.FromSeconds(15)));
        }
    }
}
