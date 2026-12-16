using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using Chaptarr.Core.Test.Common;
using Dapper;
using Microsoft.Data.Sqlite;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;
using NzbDrone.Core.Messaging.Events;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    [NonParallelizable]
    public class BookFilingSortMigrationFixture
    {
        private static readonly IEventAggregator Events = InterfaceProxy.Proxy<IEventAggregator>((_, _) => null);

        [TestCase("\"Quoted Title\"", "Q")]
        [TestCase("'Tis the Season", "T")]
        [TestCase("[ The Book", "T")]
        [TestCase("{lower}", "L")]
        [TestCase("¿Dónde Está Max?", "D")]
        [TestCase("¡Oh!", "O")]
        [TestCase("“Curly Title”", "C")]
        [TestCase("$10,000 Proposal", "#")]
        [TestCase("#Tag", "#")]
        [TestCase("*69", "#")]
        [TestCase("10 Books", "0-9")]
        [TestCase("Éclair", "E")]
        [TestCase("Книга", "К")]
        [TestCase("书", "书")]
        [TestCase("([", "#")]
        public void filing_rule_keeps_symbols_in_one_group_and_only_skips_approved_prefixes(string title, string bucket)
        {
            Assert.That(BookTitleDisplay.GetFilingBucket(BookTitleDisplay.GetFilingTitle(title)), Is.EqualTo(bucket));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void actual_upgrade_and_title_writers_preserve_one_effective_key(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, db =>
            {
                using var connection = db.OpenConnection();
                var author = DualDatabaseFixture.InsertLegacy(db, new Author
                {
                    Name = "Fixture Author", SortName = "fixture", SortNameLastFirst = "Fixture, Author",
                    CleanName = "fixtureauthor", Path = "/fixture", Added = DateTime.UtcNow
                });
                var titles = new[] { "Zulu work", "A work", "Beta work", "Other work", "Dune", "Dune", "Unicode work" };
                var editions = new[] { "\"Éclair\"", "[Alpha]", "$10,000 Proposal", "¿Dónde Está Max?", "Dune", "DUNE", "书" };
                var books = new List<Book>();
                var selected = new List<Edition>();
                for (var i = 0; i < titles.Length; i++)
                {
                    var book = DualDatabaseFixture.InsertLegacy(db, new Book
                    {
                        AuthorId = author.Id, Title = titles[i], CleanTitle = titles[i],
                        TitleSlug = "filing-" + i, Added = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                        MediaType = BookMediaType.Audiobook, AudiobookMonitored = true
                    });
                    books.Add(book);
                    selected.Add(DualDatabaseFixture.InsertLegacy(db, new Edition { BookId = book.Id, Title = editions[i], Monitored = true }));
                }

                // Real transition from the published schema, not a fixture-created replacement schema.
                var capture = new MigrationRebuildBudgetFixture.Capture();
                MigrationRebuildBudgetFixture.Upgrade(db, postgres, 131, capture);
                if (!postgres)
                {
                    Assert.That(connection.ExecuteScalar<int>(@"SELECT COUNT(*) FROM sqlite_stat1 WHERE idx = 'IX_Editions_BookId_SelectedFilingTitle'"), Is.EqualTo(1));
                    Assert.That(capture.Commands.Where(c => c.Sql.StartsWith("ANALYZE", StringComparison.Ordinal)).Select(c => c.Sql),
                        Is.EqualTo(new[] { @"ANALYZE ""IX_Editions_BookId_SelectedFilingTitle"";" }));
                    // INDEXED BY here is an eligibility check, not a production plan hint. SQLite
                    // cannot use the partial indexes if TRUE in the query differs from their predicate.
                    Assert.That(connection.Query<int>(@"SELECT ""BookId"" FROM ""Editions"" INDEXED BY ""IX_Editions_SelectedFilingTitle_BookId""
                        WHERE ""Monitored"" = TRUE AND ""SortTitle"" IS NOT NULL ORDER BY ""SortTitle"", ""BookId"""),
                        Is.EquivalentTo(books.Select(book => book.Id)));
                    Assert.That(connection.QuerySingle<string>(@"SELECT ""SortTitle"" FROM ""Editions"" INDEXED BY ""IX_Editions_BookId_SelectedFilingTitle""
                        WHERE ""BookId"" = @id AND ""Monitored"" = TRUE", new { id = books[0].Id }),
                        Is.EqualTo(BookTitleDisplay.GetFilingTitle(editions[0])));
                }

                var repository = new BookRepository(db, Events);
                var editionRepository = new EditionRepository(db, Events);
                var authorRepository = new AuthorRepository(db, Events, LogManager.GetCurrentClassLogger());
                var ordered = new[] { books[2].Id, books[1].Id, books[3].Id, books[4].Id, books[5].Id, books[0].Id, books[6].Id };
                foreach (var sort in new[] { "title", "authorName", "added" })
                {
                    Assert.That(repository.GetBookIds(true, "audiobook", ordered: true, sortKey: sort, sortDirection: "ASC"), Is.EqualTo(ordered));
                    Assert.That(Enumerable.Range(0, ordered.Length)
                        .SelectMany(offset => repository.GetBooksPaged(offset, 1, sort, "ASC", true, "audiobook").Records)
                        .Select(book => book.Id), Is.EqualTo(ordered));
                }

                var buckets = repository.GetBookBuckets("title", "ASC", true, "audiobook", null, null);
                Assert.That(buckets.Buckets["#"], Is.EqualTo(1));
                Assert.That(buckets.CumulativeIndexes["A"], Is.EqualTo(1));
                Assert.That(buckets.CumulativeIndexes["D"], Is.EqualTo(2));
                Assert.That(buckets.Buckets["D"], Is.EqualTo(3));

                // Partial title update, then selection replacement, then no-selection fallback.
                var changed = editionRepository.Get(selected[0].Id);
                changed.Title = "Aardvark";
                editionRepository.SetFields(changed, edition => edition.Title);
                Assert.That(editionRepository.Get(changed.Id).SortTitle, Is.EqualTo(BookTitleDisplay.GetFilingTitle("Aardvark")));
                Assert.That(repository.GetBooksPaged(1, 1, "title", "ASC", true, "audiobook").Records.Single().Id, Is.EqualTo(books[0].Id));
                var replacement = editionRepository.Insert(new Edition { BookId = books[0].Id, Title = "Zebra", Monitored = true });
                Assert.That(repository.GetBooksPaged(0, 10, "title", "ASC", true, "audiobook").Records.Select(b => b.Id),
                    Is.EqualTo(new[] { books[2].Id, books[1].Id, books[3].Id, books[4].Id, books[5].Id, books[0].Id, books[6].Id }));

                editionRepository.Delete(replacement.Id);
                var fallback = repository.Get(books[0].Id);
                fallback.Title = "Abacus";
                repository.SetFields(fallback, book => book.Title);
                Assert.That(repository.GetBooksPaged(1, 1, "title", "ASC", true, "audiobook").Records.Single().Id, Is.EqualTo(books[0].Id));

                // A raw owner move uses the existing row-owned key, not a stale projection.
                connection.Execute("UPDATE \"Editions\" SET \"Monitored\" = @off WHERE \"BookId\" = @id", new { off = false, id = books[1].Id });
                connection.Execute("UPDATE \"Editions\" SET \"BookId\" = @newOwner, \"Monitored\" = @on WHERE \"Id\" = @id",
                    new { newOwner = books[1].Id, on = true, id = changed.Id });
                Assert.That(repository.GetBooksPaged(1, 1, "title", "ASC", true, "audiobook").Records.Single().Id, Is.EqualTo(books[1].Id));

                var currentAuthor = authorRepository.Get(author.Id);
                currentAuthor.SortNameLastFirst = "\"Zürich, Author";
                authorRepository.SetFields(currentAuthor, a => a.SortNameLastFirst);
                Assert.That(authorRepository.Get(author.Id).FilingSortName, Is.EqualTo(BookTitleDisplay.GetFilingTitle("\"Zürich, Author")));

                MigrationRebuildBudgetFixture.Upgrade(db, postgres, 131, new MigrationRebuildBudgetFixture.Capture());
                Assert.That(connection.ExecuteScalar<long>("SELECT MAX(\"Version\") FROM \"VersionInfo\""), Is.EqualTo(131));
            }, desiredVersion: 130);
        }

        // The large upgrade gate is deliberately explicit: do not run this on every CI lane.
        [TestCase(false, Explicit = true, Reason = "Huge-library migration gate")]
        [TestCase(true, Explicit = true, Reason = "Huge-library migration gate")]
        public void huge_library_real_upgrade_and_ordered_query_measurements(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, db =>
            {
                using var connection = db.OpenConnection();
                SeedLargeLibrary(connection, postgres);
                var timer = Stopwatch.StartNew();
                var capture = new MigrationRebuildBudgetFixture.Capture();
                MigrationRebuildBudgetFixture.Upgrade(db, postgres, 131, capture);
                TestContext.Progress.WriteLine($"131 migration: {timer.ElapsedMilliseconds} ms; captured commands={capture.Commands.Count}; max captured command ms={capture.Commands.Select(c => c.ElapsedMilliseconds).DefaultIfEmpty().Max()}");
                if (!postgres)
                {
                    TestContext.Progress.WriteLine($"Scoped index ANALYZE: {capture.Commands.Single(c => c.Sql.StartsWith("ANALYZE", StringComparison.Ordinal)).ElapsedMilliseconds} ms");
                }
                Assert.That(connection.ExecuteScalar<int>("SELECT COUNT(*) FROM \"Books\" WHERE \"SortTitle\" IS NULL"), Is.Zero);
                Assert.That(connection.ExecuteScalar<int>("SELECT COUNT(*) FROM \"Editions\" WHERE \"Title\" IS NOT NULL AND \"SortTitle\" IS NULL"), Is.Zero);
                var sql = new List<string>();
                var planDatabase = postgres ? db : new MainDatabase(new Database("main", () =>
                {
                    var queryConnection = (SqliteConnection)db.OpenConnection();
                    SQLitePCL.raw.sqlite3_profile(queryConnection.Handle, (_, statement, _) =>
                    {
                        if (statement.Contains("UNION ALL") || statement.Contains("AS \"Prefix\"")) sql.Add(statement);
                    }, null);
                    return queryConnection;
                }));
                var repository = new BookRepository(planDatabase, Events);
                foreach (var media in new[] { "audiobook", "ebook", null })
                {
                    foreach (var direction in new[] { "ASC", "DESC" })
                    {
                        sql.Clear();
                        timer.Restart();
                        var first = repository.GetBooksPaged(0, 200, "title", direction, true, media);
                        TestContext.Progress.WriteLine($"{media ?? "all"} {direction}: first {timer.ElapsedMilliseconds}ms, count {first.TotalCount}");
                        timer.Restart();
                        var last = repository.GetBooksPaged(Math.Max(0, first.TotalCount - 200), 200, "title", direction, true, media);
                        TestContext.Progress.WriteLine($"{media ?? "all"} {direction}: deep {timer.ElapsedMilliseconds}ms");
                        timer.Restart();
                        var ids = repository.GetBookIds(true, media, ordered: true, sortKey: "title", sortDirection: direction);
                        TestContext.Progress.WriteLine($"{media ?? "all"} {direction}: ordered IDs {timer.ElapsedMilliseconds}ms");
                        Assert.That(ids.Count, Is.EqualTo(first.TotalCount));
                        Assert.That(ids.Take(200), Is.EqualTo(first.Records.Select(b => b.Id)));
                        Assert.That(ids.Skip(Math.Max(0, first.TotalCount - 200)), Is.EqualTo(last.Records.Select(b => b.Id)));
                        if (!postgres && media == "audiobook")
                        {
                            LogSqlitePlan(connection, $"{direction} first", sql[0], 0);
                            LogSqlitePlan(connection, $"{direction} deep", sql[1], first.TotalCount - 200);
                            LogSqlitePlan(connection, $"{direction} ordered IDs", sql[2]);
                        }
                    }
                    sql.Clear();
                    timer.Restart();
                    var buckets = repository.GetBookBuckets("title", "ASC", true, media, null, null);
                    TestContext.Progress.WriteLine($"{media ?? "all"}: buckets/footer {timer.ElapsedMilliseconds}ms, count {buckets.TotalCount}");
                    Assert.That(buckets.Buckets.Values.Sum(), Is.EqualTo(buckets.TotalCount));
                    if (!postgres && media == "audiobook") LogSqlitePlan(connection, "buckets", sql.Single());
                    timer.Restart();
                    var added = repository.GetBooksPaged(0, 200, "added", "ASC", true, media);
                    TestContext.Progress.WriteLine($"{media ?? "all"}: Added sort {timer.ElapsedMilliseconds}ms, count {added.TotalCount}");
                    Assert.That(added.TotalCount, Is.EqualTo(buckets.TotalCount));
                }
            }, desiredVersion: 130);
        }

        private static void LogSqlitePlan(IDbConnection connection, string operation, string sql, int? offset = null)
        {
            var parameters = new { mediaType = (int)BookMediaType.Audiobook, pageSize = 200, offset };
            var plan = connection.Query<(int Id, int Parent, int Unused, string Detail)>("EXPLAIN QUERY PLAN " + sql, parameters);
            TestContext.Progress.WriteLine($"SQLite audiobook {operation} plan: {string.Join(" | ", plan.Select(row => row.Detail))}");
        }

        internal static void SeedLargeLibrary(IDbConnection connection, bool postgres)
        {
            const int books = 700000;
            const int editions = 1300000;
            const int authors = 8000;
            var identity = postgres ? "OVERRIDING SYSTEM VALUE" : string.Empty;
            var timer = Stopwatch.StartNew();
            string Range(bool pg) => pg ? "SELECT id FROM generate_series(@first, @last) AS id" :
                "WITH RECURSIVE nums(id) AS (SELECT @first UNION ALL SELECT id+1 FROM nums WHERE id<@last) SELECT id FROM nums";
            var rows = Range(postgres);
            foreach (var (table, count, sql) in new[]
            {
                ("Authors", authors, $@"INSERT INTO ""Authors"" (""Id"", ""Name"", ""CleanName"", ""SortNameLastFirst"", ""Path"", ""Added"", ""Monitored"") {identity}
                    SELECT id, 'Author ' || id, 'author' || id, 'Author ' || id, '/fixture/' || id, CURRENT_TIMESTAMP, TRUE FROM ({rows}) n"),
                ("Books", books, $@"INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""Added"", ""AnyEditionOk"", ""ProviderIds"") {identity}
                    SELECT id, (id % {authors}) + 1, 'Work title ' || id, 'worktitle' || id, CASE WHEN id % 20 = 0 THEN 1 ELSE 0 END,
                    CURRENT_TIMESTAMP, TRUE, '{{""work"":[""hc:' || id || '"",""gr:' || id || '""]}}' FROM ({rows}) n"),
                ("Editions", editions, $@"INSERT INTO ""Editions"" (""Id"", ""BookId"", ""Title"", ""Monitored"", ""ProviderIds"", ""Isbn10"", ""Isbn13"") {identity}
                    SELECT id, ((id-1) % {books}) + 1,
                    CASE WHEN id % 7 = 0 THEN '$' WHEN id % 7 = 1 THEN '""É' WHEN id % 7 = 2 THEN '[ ' WHEN id % 7 = 3 THEN '¿' ELSE '' END ||
                    'Edition title ' || id || ' with a representative longer title and subtitle',
                    id <= {books} AND id % 20 <> 1, '{{""edition"":[""hc:' || id || '"",""gr:' || id || '""]}}',
                    CASE WHEN id % 5 <> 0 THEN CAST(1000000000 + id AS TEXT) END,
                    CASE WHEN id % 6 <> 0 THEN CAST(9780000000000 + id AS TEXT) END FROM ({rows}) n")
            })
            {
                for (var first = 1; first <= count; first += 10000)
                {
                    connection.Execute(sql, new { first, last = Math.Min(count, first + 9999) }, commandTimeout: 300);
                }

                TestContext.Progress.WriteLine($"Seeded {count} {table} in {timer.ElapsedMilliseconds}ms");
            }

            var aliases = connection.ExecuteScalar<long>("SELECT COUNT(*) FROM \"ProviderAliasIndex\"");
            TestContext.Progress.WriteLine($"Synthetic baseline books={books}, editions={editions}, authors={authors}, aliases={aliases}");
            Assert.That(aliases, Is.GreaterThanOrEqualTo(4000000));
        }
    }
}
