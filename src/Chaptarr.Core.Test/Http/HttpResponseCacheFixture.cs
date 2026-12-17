using System;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Chaptarr.Core.Test.Common;
using Dapper;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;
using NzbDrone.Core.Housekeeping.Housekeepers;
using NzbDrone.Core.Http;
using NzbDrone.Core.MetadataSource.Audible;
using NzbDrone.Core.MetadataSource.Goodreads;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Http
{
    [TestFixture]
    [NonParallelizable]
    public class HttpResponseCacheFixture
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [TestCase(false, 0)]
        [TestCase(true, 0)]
        [TestCase(false, 1300000, Explicit = true, Reason = "Huge cache migration gate")]
        [TestCase(true, 1300000, Explicit = true, Reason = "Huge cache migration gate")]
        public void upgrade_keeps_the_highest_id_per_url_and_prevents_duplicates(bool postgres, int extraRows)
        {
            DualDatabaseFixture.Run(postgres, db =>
            {
                using var connection = db.OpenConnection();
                const string insert = """
                    INSERT INTO "HttpResponse" ("Url","LastRefresh","Expiry","Value","StatusCode")
                    VALUES (@url,@stamp,@stamp,@value,200)
                    """;
                var now = DateTime.UtcNow;
                connection.Execute(insert, new { url = "a", stamp = now, value = "lower id" });
                connection.Execute(insert, new { url = "b", stamp = now, value = "single" });
                connection.Execute(insert, new { url = "a", stamp = now.AddDays(-1), value = "higher id" });

                if (extraRows > 0)
                {
                    var numbers = postgres ? "SELECT generate_series(1,@extraRows)"
                        : "SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < @extraRows";
                    connection.Execute($"""
                        WITH RECURSIVE numbers(n) AS ({numbers})
                        INSERT INTO "HttpResponse" ("Url","LastRefresh","Expiry","Value","StatusCode")
                        SELECT 'https://cache.test/search?q=' || CASE WHEN n <= 47 THEN 1 ELSE n - n % 5 / 4 END,
                               CURRENT_TIMESTAMP,CURRENT_TIMESTAMP,'cached',200 FROM numbers
                        """, new { extraRows }, commandTimeout: 120);
                }

                var expected = connection.ExecuteScalar<long>("""SELECT COUNT(DISTINCT "Url") FROM "HttpResponse" """);
                var timer = Stopwatch.StartNew();
                new MigrationController(Logger, null).Migrate(connection.ConnectionString,
                    new MigrationContext(MigrationType.Cache, 132), db.DatabaseType);
                TestContext.Progress.WriteLine($"Cache upgrade postgres={postgres} rows={extraRows + 3} urls={expected} ms={timer.ElapsedMilliseconds}");

                Assert.That(connection.ExecuteScalar<long>("""SELECT COUNT(*) FROM "HttpResponse" """), Is.EqualTo(expected));
                Assert.That(connection.Query<string>("""SELECT "Value" FROM "HttpResponse" WHERE "Url" IN ('a','b') ORDER BY "Url" """),
                    Is.EqualTo(new[] { "higher id", "single" }));
                Assert.Catch<DbException>(() => connection.Execute(insert, new { url = "a", stamp = now, value = "duplicate" }));
            }, MigrationType.Cache, desiredVersion: 131);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void simultaneous_goodreads_searches_share_one_stored_answer(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, db =>
            {
                var repo = new CachedHttpResponseRepository(new CacheDatabase(db), null);
                using var misses = new Barrier(2);
                var calls = 0;
                var client = Proxy<IHttpClient>((_, args) =>
                {
                    if (Interlocked.Increment(ref calls) > 2 || !misses.SignalAndWait(TimeSpan.FromSeconds(10)))
                        throw new InvalidOperationException("Expected two overlapping misses and a subsequent cache hit");

                    return new HttpResponse((HttpRequest)args[0], new HttpHeader(),
                        """[{"bookId":1,"title":"World Champions!"}]""", HttpStatusCode.OK);
                });
                var search = new GoodreadsSearchProxy(new CachedHttpResponseService(repo, client, Logger), Logger);
                const string term = "james patterson - world champions!";
                Parallel.Invoke(() => Assert.That(search.Search(term), Has.Count.EqualTo(1)),
                                () => Assert.That(search.Search(term), Has.Count.EqualTo(1)));

                Assert.That(repo.All().Count(), Is.EqualTo(1));
                Assert.That(search.Search(term), Has.Count.EqualTo(1));
                Assert.That(calls, Is.EqualTo(2));
            }, MigrationType.Cache);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void audible_refreshes_in_place_and_expired_entries_are_trimmed(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, db =>
            {
                var cache = new CacheDatabase(db);
                var repo = new CachedHttpResponseRepository(cache, null);
                var calls = 0;
                var client = Proxy<IHttpClient>((_, args) => new HttpResponse((HttpRequest)args[0], new HttpHeader(),
                    System.Text.Json.JsonSerializer.Serialize(new { product = new { asin = "A1", title = $"Answer {++calls}" } }),
                    HttpStatusCode.OK));
                var audible = new AudibleCatalogProxy(new CachedHttpResponseService(repo, client, Logger), Logger);
                Assert.That(audible.GetBookInfo("A1").Title, Is.EqualTo("Answer 1"));
                Assert.That(audible.GetBookInfo("A1").Title, Is.EqualTo("Answer 1"));
                var row = repo.All().Single();

                void Expire()
                {
                    using var connection = cache.OpenConnection();
                    connection.Execute("""UPDATE "HttpResponse" SET "Expiry" = @expiry""", new { expiry = DateTime.UtcNow.AddHours(-1) });
                }

                Expire();
                Assert.That(audible.GetBookInfo("A1").Title, Is.EqualTo("Answer 2"));
                Assert.That(repo.FindByUrl(row.Url).Id, Is.EqualTo(row.Id));
                var trim = new TrimHttpCache(cache);
                trim.Clean();
                Assert.That(audible.GetBookInfo("A1").Title, Is.EqualTo("Answer 2"));
                Expire();
                trim.Clean();
                Assert.That(repo.FindByUrl(row.Url), Is.Null);
            }, MigrationType.Cache);
        }
    }
}
