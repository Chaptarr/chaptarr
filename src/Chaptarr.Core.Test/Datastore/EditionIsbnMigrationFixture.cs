using System;
using System.Diagnostics;
using System.Linq;
using Chaptarr.Core.Test.Common;
using Dapper;
using NUnit.Framework;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    [NonParallelizable]
    public class EditionIsbnMigrationFixture
    {
        [Test]
        public void postgres_retries_both_indexes_after_the_second_statement_fails()
        {
            DualDatabaseFixture.Run(true, db =>
            {
                using var connection = db.OpenConnection();
                connection.Execute(@"ALTER TABLE ""Editions"" RENAME COLUMN ""Isbn13"" TO ""Unavailable""");
                Assert.Catch(() => MigrationRebuildBudgetFixture.Upgrade(db, true, 132, new MigrationRebuildBudgetFixture.Capture()));
                Assert.That(connection.ExecuteScalar<int>(@"SELECT MAX(""Version"") FROM ""VersionInfo"""), Is.EqualTo(131));
                Assert.That(connection.ExecuteScalar<int>("SELECT COUNT(*) FROM pg_indexes WHERE indexname='ix_editions_isbn10_partial'"), Is.Zero);
                connection.Execute(@"ALTER TABLE ""Editions"" RENAME COLUMN ""Unavailable"" TO ""Isbn13""");
                MigrationRebuildBudgetFixture.Upgrade(db, true, 132, new MigrationRebuildBudgetFixture.Capture());
                Assert.That(connection.ExecuteScalar<int>("SELECT COUNT(*) FROM pg_indexes WHERE indexname IN ('ix_editions_isbn10_partial', 'ix_editions_isbn13_partial')"), Is.EqualTo(2));
            }, desiredVersion: 131);
        }

        [TestCase(false, Explicit = true, Reason = "Huge-library migration gate")]
        [TestCase(true, Explicit = true, Reason = "Huge-library migration gate")]
        public void huge_library_edition_isbn_upgrade(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, db =>
            {
                using var connection = db.OpenConnection();
                BookFilingSortMigrationFixture.SeedLargeLibrary(connection, postgres);
                long Storage() => connection.ExecuteScalar<long>(postgres
                    ? "SELECT pg_database_size(current_database())"
                    : "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size()");
                const string counts = @"SELECT COUNT(*), COUNT(""Isbn10""), COUNT(""Isbn13"") FROM ""Editions""";
                var before = connection.QuerySingle<(long, long, long)>(counts);
                var bytes = Storage();
                var capture = new MigrationRebuildBudgetFixture.Capture();
                var timer = Stopwatch.StartNew();
                MigrationRebuildBudgetFixture.Upgrade(db, postgres, 132, capture);
                timer.Stop();
                TestContext.Progress.WriteLine($"132 postgres={postgres} rows={before} ms={timer.ElapsedMilliseconds} bytesAdded={Storage()-bytes} DDLms={string.Join(",", capture.Commands.Select(c => c.ElapsedMilliseconds))}");
                Assert.That(before.Item1, Is.EqualTo(1300000));
                Assert.That(before.Item2, Is.GreaterThan(900000));
                Assert.That(before.Item3, Is.GreaterThan(900000));
                Assert.That(connection.QuerySingle<(long, long, long)>(counts), Is.EqualTo(before));
                Assert.That(capture.Commands.Count, Is.EqualTo(postgres ? 2 : 0));
                Assert.That(connection.ExecuteScalar<int>(@"SELECT MAX(""Version"") FROM ""VersionInfo"""), Is.EqualTo(132));

                var again = new MigrationRebuildBudgetFixture.Capture();
                MigrationRebuildBudgetFixture.Upgrade(db, postgres, 132, again);
                Assert.That(again.Commands, Is.Empty);
                foreach (var column in new[] { "Isbn10", "Isbn13" })
                {
                    var query = $@"SELECT ""Id"" FROM ""Editions"" WHERE ""{column}"" IS NOT NULL AND LENGTH(""{column}"") > 0 AND ""{column}"" = @value";
                    var args = new { value = column == "Isbn10" ? "1000012341" : "9780000012341" };
                    var plan = postgres ? string.Join(" ", connection.Query<string>("EXPLAIN " + query, args))
                        : string.Join(" ", connection.Query("EXPLAIN QUERY PLAN " + query, args).Select(row => (string)row.detail));
                    TestContext.Progress.WriteLine(plan);
                    Assert.That(plan, Does.Contain("IX_Editions_" + column + "_Partial").IgnoreCase);
                    Assert.That(connection.Query<int>(query, args).Single(), Is.EqualTo(12341));
                }
            }, desiredVersion: 131);
        }
    }
}
