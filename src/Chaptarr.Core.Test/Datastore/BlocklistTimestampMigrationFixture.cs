using System;
using System.Collections.Generic;
using System.Linq;
using Chaptarr.Core.Test.Common;
using Dapper;
using NLog;
using Npgsql;
using NUnit.Framework;
using NzbDrone.Core.Blocklisting;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    [NonParallelizable]
    public class BlocklistTimestampMigrationFixture
    {
        [TestCase(false)]
        [TestCase(true)]
        public void preserves_existing_values_and_blocks_new_usenet_releases_after_upgrade(bool postgres)
        {
            // v0.9.1000 shipped migration 128. Exercise the real upgrade, including the adjacent index migration.
            DualDatabaseFixture.Run(postgres, baseline =>
            {
                using var baselineConnection = baseline.OpenConnection();
                var connectionString = baselineConnection.ConnectionString;
                var logger = LogManager.GetCurrentClassLogger();
                var before = new AuthorRepository(baseline, null, logger).Insert(new Author
                {
                    Name = "Fixture Author",
                    CleanName = "fixtureauthor",
                    HardcoverAuthorId = "hc:8871",
                    Path = TestContext.CurrentContext.WorkDirectory,
                    Added = DateTime.UtcNow
                });
                var instant = new DateTime(2021, 6, 1, 21, 58, 22, DateTimeKind.Utc);
                var original = Release("Correct legacy release", instant);
                var shifted = Release("Legacy release written under Berlin", instant);
                var utc = postgres ? PostgresDatabase(connectionString, "UTC") : baseline;
                var local = postgres ? PostgresDatabase(connectionString, "Europe/Berlin") : baseline;

                Service(utc, before, logger).Block(Remote(before, original), "Failed");
                Service(local, before, logger).Block(Remote(before, shifted), "Failed");
                if (postgres)
                {
                    Assert.That(Service(local, before, logger).Blocklisted(before.Id, shifted), Is.False,
                        "An actual release written by the old Blocklist path under a non-UTC zone must reproduce the miss.");
                }

                var prior = new BlocklistRepository(utc, null).All().OrderBy(row => row.Id).ToArray();
                using var inspect = local.OpenConnection();
                var heapBefore = postgres ? inspect.ExecuteScalar<long>(@"
                    SELECT pg_relation_filenode('""Blocklist""'::regclass)") : 0;
                Assert.That(ReadDateTypes(local), Is.All.EqualTo(postgres ? "timestamp without time zone" : "DATETIME"));
                new MigrationController(logger, null).Migrate(inspect.ConnectionString,
                    new MigrationContext(MigrationType.Main, 130), local.DatabaseType);

                Assert.That(ReadDateTypes(local), Is.All.EqualTo(postgres ? "timestamp with time zone" : "DATETIME"));
                if (postgres)
                {
                    Assert.That(inspect.ExecuteScalar<long>(@"SELECT pg_relation_filenode('""Blocklist""'::regclass)"),
                        Is.EqualTo(heapBefore), "The UTC cast should keep the existing table file.");
                }

                var after = new BlocklistRepository(local, null).All().OrderBy(row => row.Id).ToArray();
                Assert.That(after.Select(row => (row.Id, row.Date, row.PublishedDate)), Is.EqualTo(
                    prior.Select(row => (row.Id, row.Date, row.PublishedDate))), "Do not guess the timezone of any legacy rows.");

                var newRelease = Release("New release written under Berlin", instant);
                var service = Service(local, before, logger);
                service.Block(Remote(before, newRelease), "Failed");
                var reloaded = new BlocklistRepository(local, null).All().Single(row => row.SourceTitle == newRelease.Title);
                Assert.That(reloaded.PublishedDate, Is.EqualTo(instant));
                Assert.That(reloaded.PublishedDate.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
                Assert.That(reloaded.Date.Kind, Is.EqualTo(DateTimeKind.Utc));
                Assert.That(service.Blocklisted(before.Id, original), Is.True);
                Assert.That(service.Blocklisted(before.Id, newRelease), Is.True);
                Assert.That(service.Blocklisted(before.Id, Release("A different eligible release", instant)), Is.False);
            }, desiredVersion: 128);
        }

        [TestCase(false, MigrationType.Main)]
        [TestCase(true, MigrationType.Main)]
        [TestCase(false, MigrationType.Log)]
        [TestCase(true, MigrationType.Log)]
        [TestCase(false, MigrationType.Cache)]
        [TestCase(true, MigrationType.Cache)]
        public void upgrades_owned_timestamps_without_changing_legacy_values(bool postgres, MigrationType type)
        {
            DualDatabaseFixture.Run(postgres, baseline =>
            {
                using var connection = baseline.OpenConnection();
                var utc = postgres ? PostgresDatabase(connection.ConnectionString, "UTC") : baseline;
                var local = postgres ? PostgresDatabase(connection.ConnectionString, "America/New_York") : baseline;
                using var seed = utc.OpenConnection();
                string insert;
                string read;
                switch (type)
                {
                    case MigrationType.Main:
                        insert = """
                            INSERT INTO "Commands" ("Name","Body","Priority","Status","Trigger","QueuedAt")
                            VALUES ('Queue survives','{}',0,0,0,@instant);
                            """;
                        read = """SELECT "QueuedAt" FROM "Commands" WHERE "Name" = 'Queue survives'""";
                        break;
                    case MigrationType.Log:
                        insert = """
                            INSERT INTO "Logs" ("Message","Time","Logger","Level")
                            VALUES ('Existing log',@instant,'Fixture','Warn');
                            """;
                        read = """SELECT "Time" FROM "Logs" WHERE "Message" = 'Existing log'""";
                        break;
                    case MigrationType.Cache:
                        insert = """
                            INSERT INTO "HttpResponse" ("Url","LastRefresh","Expiry","Value","StatusCode")
                            VALUES ('fixture',@instant,@instant,'{}',200);
                            """;
                        read = """SELECT "Expiry" FROM "HttpResponse" WHERE "Url" = 'fixture'""";
                        break;
                    default:
                        throw new System.ArgumentOutOfRangeException(nameof(type));
                }

                var instant = new DateTime(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc);
                seed.Execute(insert, new { instant });
                string[] originalShape = null;
                if (!postgres)
                {
                    originalShape = seed.Query<string>("SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY name").ToArray();
                }

                using var app = local.OpenConnection();
                var runner = new MigrationController(LogManager.GetCurrentClassLogger(), null);
                runner.Migrate(app.ConnectionString, new MigrationContext(type, 130), local.DatabaseType);
                Assert.That(app.QuerySingle<DateTime>(read), Is.EqualTo(instant));

                if (!postgres)
                {
                    Assert.That(app.Query<string>("SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY name"), Is.EqualTo(originalShape));
                }
            }, migrationType: type, desiredVersion: 129);
        }

        private static IMainDatabase PostgresDatabase(string connectionString, string zone) =>
            new MainDatabase(new Database("main", () =>
            {
                var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
                    { Timezone = zone, Pooling = false }.ConnectionString);
                connection.Open();
                return connection;
            }));

        private static string[] ReadDateTypes(IMainDatabase database)
        {
            using var connection = database.OpenConnection();
            var sql = database.DatabaseType == DatabaseType.PostgreSQL
                ? """
                    SELECT data_type FROM information_schema.columns
                    WHERE table_schema = current_schema() AND table_name = 'Blocklist' AND column_name IN ('Date', 'PublishedDate')
                    """
                : """SELECT upper(type) FROM pragma_table_info('Blocklist') WHERE name IN ('Date', 'PublishedDate')""";
            var types = connection.Query<string>(sql).ToArray();
            Assert.That(types, Has.Length.EqualTo(2));
            return types;
        }

        private static ReleaseInfo Release(string title, DateTime instant) => new()
        {
            Title = title,
            Indexer = "Fixture Indexer",
            Size = 123_456,
            PublishDate = instant,
            DownloadProtocol = DownloadProtocol.Usenet
        };

        private static RemoteBook Remote(Author author, ReleaseInfo release) => new()
        {
            Author = author,
            Books = new List<Book>(),
            ParsedBookInfo = new ParsedBookInfo { Quality = new QualityModel(Quality.EPUB) },
            Release = release
        };

        private static BlocklistService Service(IMainDatabase database, Author author, Logger logger) =>
            new(new BlocklistRepository(database, null),
                InterfaceProxy.Proxy<IAuthorService>((_, _) => author), null, logger);
    }
}
