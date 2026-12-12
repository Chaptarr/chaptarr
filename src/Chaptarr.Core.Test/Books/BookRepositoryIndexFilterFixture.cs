using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using Dapper;
using Microsoft.Data.Sqlite;
using Npgsql;
using NUnit.Framework;
using NzbDrone.Common.Messaging;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;

namespace Chaptarr.Core.Test.Books
{
    [TestFixture]
    public class BookRepositoryIndexFilterFixture
    {
        private sealed class StubEventAggregator : IEventAggregator
        {
            public void PublishEvent<TEvent>(TEvent @event)
                where TEvent : class, IEvent
            {
            }
        }

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            if (TableMapping.Mapper.TableMap.Count == 0)
            {
                TableMapping.Map();
            }
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void search_eligible_ids_require_book_and_author_monitoring_and_a_profile_for_the_same_format(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                Assert.That(repository.GetBookIds(includeUnmonitored: true, mediaType: "ebook"), Is.EquivalentTo(new[] { 1, 2, 3, 4, 5, 8 }));
                Assert.That(repository.GetBookIds(includeUnmonitored: true, mediaType: "ebook", searchEligibleOnly: true), Is.EquivalentTo(new[] { 1, 3, 4, 5 }));
                Assert.That(repository.GetBookIds(includeUnmonitored: true, mediaType: "audiobook", searchEligibleOnly: true), Is.EquivalentTo(new[] { 7 }));
                Assert.That(repository.GetBookIds(includeUnmonitored: true, searchEligibleOnly: true), Is.EquivalentTo(new[] { 1, 3, 4, 5, 7 }));
                Assert.That(repository.GetBookIds(includeUnmonitored: true, mediaType: "ebook", missing: true, searchEligibleOnly: true), Is.EquivalentTo(new[] { 1, 5 }));
            }, seed: connection => connection.Execute("UPDATE \"Authors\" SET \"EbookQualityProfileId\" = NULL WHERE \"Id\" = 30"));
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void paged_index_sorts_selected_edition_values_and_uses_the_same_order_for_ids_and_pages(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                void AssertOrder(string key, string media, string direction, params int[] expected)
                {
                    var ordered = repository.GetBookIds(includeUnmonitored: true, mediaType: media, ordered: true, sortKey: key, sortDirection: direction);
                    Assert.That(ordered, Is.EqualTo(expected), $"{media} {key} {direction}");
                    var records = Enumerable.Range(0, (expected.Length + 1) / 2 + 1)
                        .Select(offset => repository.GetBooksPaged(offset * 2, 2, key, direction, true, media, null, null))
                        .ToList();
                    Assert.That(records.Select(page => page.TotalCount), Is.All.EqualTo(expected.Length));
                    Assert.That(records.SelectMany(page => page.Records).Select(book => book.Id), Is.EqualTo(expected));
                    Assert.That(records.Last().Records, Is.Empty);
                }

                AssertOrder("title", "ebook", "ASC", 3, 5, 2, 4, 8, 1);
                AssertOrder("cleanTitle", "ebook", "DESC", 1, 8, 4, 2, 5, 3);
                AssertOrder("authorTitle", "ebook", "ASC", 8, 3, 5, 2, 4, 1);
                AssertOrder("authorName", "ebook", "ASC", 3, 5, 2, 4, 1, 8);
                AssertOrder("releaseDate", "ebook", "ASC", 1, 3, 2, 4, 5, 8);
                AssertOrder("releaseDate", "ebook", "DESC", 5, 4, 3, 2, 1, 8);
                AssertOrder("added", "ebook", "ASC", 1, 3, 2, 4, 5, 8);
                AssertOrder("added", "ebook", "DESC", 8, 5, 4, 3, 2, 1);
                AssertOrder("ratings", "ebook", "ASC", 8, 3, 5, 4, 2, 1);
                AssertOrder("rating", "ebook", "DESC", 1, 2, 4, 5, 3, 8);
                AssertOrder("qualityProfileId", "ebook", "ASC", 8, 3, 5, 2, 4, 1);
                AssertOrder("path", "ebook", "DESC", 3, 5, 2, 4, 1, 8);
                AssertOrder("status", "ebook", "ASC", 2, 5, 1, 8, 3, 4);
                AssertOrder("sizeOnDisk", "ebook", "DESC", 8, 4, 3, 5, 2, 1);
                AssertOrder("bookFileCount", "ebook", "ASC", 5, 2, 1, 3, 4, 8);
                AssertOrder("narrator", "ebook", "ASC", 3, 5, 2, 4, 8, 1);
                AssertOrder("narrator", "audiobook", "ASC", 7, 6, 9);
                AssertOrder("narrator", "audiobook", "DESC", 6, 7, 9);
                AssertOrder("duration", "audiobook", "ASC", 7, 6, 9);
                AssertOrder("duration", "audiobook", "DESC", 6, 7, 9);
                AssertOrder("id", "audiobook", "DESC", 9, 7, 6);

                var buckets = repository.GetBookBuckets("authorTitle", "ASC", true, "ebook", null, null);
                Assert.That(buckets.CumulativeIndexes["B"], Is.Zero);
                Assert.That(buckets.CumulativeIndexes["Z"], Is.EqualTo(1));
                Assert.That(buckets.FooterStatistics.TotalBooks, Is.EqualTo(6));

                // Each sort is already checked above. Use the author join for the filter/ID/page
                // contract here: it catches ambiguous predicates and membership drift without
                // repeating the whole sort-by-filter cross-product on every CI run.
                var filters = new (bool? Downloaded, bool? Monitored, bool? Missing, bool? Wanted, bool? Library)[]
                {
                    (null, null, null, null, null), (null, true, null, null, null), (null, false, null, null, null),
                    (true, null, null, null, null), (null, null, true, null, null), (null, null, null, true, null), (null, null, null, null, true)
                };
                foreach (var media in new[] { "ebook", "audiobook", null })
                foreach (var filter in filters)
                {
                    var ids = repository.GetBookIds(true, media, filter.Downloaded, filter.Monitored, filter.Missing, filter.Wanted, filter.Library);
                    var footer = repository.GetBookBuckets("title", "ASC", true, media, filter.Downloaded, filter.Monitored, filter.Missing, filter.Wanted, filter.Library);
                    Assert.That(footer.FooterStatistics.TotalBooks, Is.EqualTo(ids.Count));
                    const string key = "authorTitle";
                    foreach (var direction in new[] { "ASC", "DESC" })
                    {
                        var ordered = repository.GetBookIds(true, media, filter.Downloaded, filter.Monitored, filter.Missing, filter.Wanted, filter.Library,
                            ordered: true, sortKey: key, sortDirection: direction);
                        var first = repository.GetBooksPaged(0, 2, key, direction, true, media, filter.Downloaded, filter.Monitored, filter.Missing, filter.Wanted, filter.Library);
                        var next = repository.GetBooksPaged(2, 2, key, direction, true, media, filter.Downloaded, filter.Monitored, filter.Missing, filter.Wanted, filter.Library);
                        Assert.That(ordered, Is.EquivalentTo(ids), $"{media} {key} {filter}");
                        Assert.That(first.TotalCount, Is.EqualTo(ids.Count));
                        Assert.That(first.Records.Concat(next.Records).Select(book => book.Id), Is.EqualTo(ordered.Take(4)));
                    }
                }
            }, seed: connection => SeedIndexSortValues(connection, databaseType));
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void paged_sort_uses_edition_title_then_id_for_equal_primary_values(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                foreach (var direction in new[] { "ASC", "DESC" })
                {
                    var expected = direction == "ASC" ? new[] { 2, 3, 1, 4, 5, 8 } : new[] { 5, 4, 2, 3, 1, 8 };
                    var ids = repository.GetBookIds(true, "ebook", ordered: true, sortKey: "releaseDate", sortDirection: direction);
                    Assert.That(ids, Is.EqualTo(expected));
                    var pages = Enumerable.Range(0, expected.Length)
                        .Select(page => repository.GetBooksPaged(page, 1, "releaseDate", direction, true, "ebook", null, null))
                        .ToList();
                    Assert.That(pages.Select(page => page.TotalCount), Is.All.EqualTo(expected.Length));
                    Assert.That(pages.SelectMany(page => page.Records).Select(book => book.Id), Is.EqualTo(expected));
                }
            }, seed: connection => connection.Execute(@"
                UPDATE ""Editions"" SET ""Title"" = CASE WHEN ""BookId"" = 1 THEN 'Zulu' ELSE 'Alpha' END,
                    ""ReleaseDate"" = @first WHERE ""BookId"" IN (1, 2, 3);
                UPDATE ""Editions"" SET ""ReleaseDate"" = @second WHERE ""BookId"" = 4;
                UPDATE ""Editions"" SET ""ReleaseDate"" = @third WHERE ""BookId"" = 5;
                UPDATE ""Books"" SET ""ReleaseDate"" = NULL WHERE ""Id"" = 8;",
                new
                {
                    first = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    second = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    third = new DateTime(2002, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                }));
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void rating_sort_does_not_read_invalid_json_from_other_formats(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                var page = repository.GetBooksPaged(0, 2, "ratings", "DESC", true, "ebook", null);
                Assert.That(page.TotalCount, Is.EqualTo(6));
                Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(new[] { 3, 4 }));
            }, seed: connection => connection.Execute(@"
                UPDATE ""Editions"" SET ""Ratings"" = 'not-json' WHERE ""Id"" = 60;
                UPDATE ""Editions"" SET ""Ratings"" = '{""value"": 1}' WHERE ""Id"" = 30;
                UPDATE ""Editions"" SET ""Ratings"" = '{""value"": 0.5}' WHERE ""Id"" = 40;"));
        }

        private static void SeedIndexSortValues(IDbConnection connection, DatabaseType databaseType)
        {
            var disabled = databaseType == DatabaseType.PostgreSQL ? "FALSE" : "0";
            var enabled = databaseType == DatabaseType.PostgreSQL ? "TRUE" : "1";
            connection.Execute($@"
                UPDATE ""Authors"" SET ""SortNameLastFirst"" = CASE ""Id"" WHEN 10 THEN 'Zora' WHEN 20 THEN 'Ava' ELSE 'Bea' END,
                    ""SortName"" = CASE ""Id"" WHEN 10 THEN 'Aaa' WHEN 20 THEN 'Mmm' ELSE 'Zzz' END,
                    ""EbookPath"" = CASE ""Id"" WHEN 10 THEN '/z' ELSE '/a' END;
                INSERT INTO ""QualityProfiles"" VALUES (501, 'Zulu'), (502, 'Alpha'), (601, 'Beta'), (602, 'Gamma');
                UPDATE ""Books"" SET ""Ratings"" = '{{""value"": 1.0}}';
                UPDATE ""Books"" SET ""ReleaseDate"" = NULL WHERE ""Id"" = 8;
                UPDATE ""Books"" SET ""AnyEditionOk"" = {disabled}, ""DurationMinutes"" = CASE ""Id"" WHEN 6 THEN 120 ELSE 60 END WHERE ""Id"" IN (6, 7);
                INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""AudiobookMonitored"", ""EbookMonitored"", ""AnyEditionOk"", ""DurationMinutes"")
                    VALUES (9, 20, 'Hidden narrator', 'hidden narrator', 0, {disabled}, {disabled}, {enabled}, 30);
                INSERT INTO ""Editions"" (""Id"", ""BookId"", ""Monitored"", ""Title"", ""NarratorNames"") VALUES (90, 9, {enabled}, 'Echo', '[""Alpha""]');
                UPDATE ""Editions"" SET ""Title"" = CASE ""BookId"" WHEN 1 THEN 'Zeta' WHEN 2 THEN 'Delta' WHEN 3 THEN 'Alpha' WHEN 4 THEN 'Gamma' WHEN 5 THEN 'Beta' WHEN 6 THEN 'Charlie' WHEN 7 THEN 'Bravo' WHEN 8 THEN 'Omega' ELSE ""Title"" END;
                UPDATE ""Editions"" SET ""Narrator"" = 'Ada', ""NarratorNames"" = '["" Zoe "", ""Ada"", ""zoe""]' WHERE ""Id"" = 60;
                UPDATE ""Editions"" SET ""Narrator"" = 'Zulu', ""NarratorNames"" = '[""Beta""]' WHERE ""Id"" = 70;
                UPDATE ""Editions"" SET ""NarratorNames"" = '[""Narrator""]' WHERE ""Id"" = 30;
                UPDATE ""Editions"" SET ""Ratings"" = CASE ""BookId"" WHEN 1 THEN '{{""value"":1}}' WHEN 2 THEN '{{""value"":0.9}}' WHEN 3 THEN '{{""value"":0.1}}' WHEN 4 THEN '{{""value"":0.5}}' WHEN 5 THEN '{{""value"":0.3}}' ELSE NULL END;");
            foreach (var id in Enumerable.Range(1, 8))
            {
                // IDs 2 and 3 tie across a two-row page boundary, but their titles sort in reverse ID order.
                var date = new DateTime(2000 + (id == 3 ? 2 : id), 1, 1, 0, 0, 0, DateTimeKind.Utc);
                connection.Execute(@"UPDATE ""Books"" SET ""Added"" = @date WHERE ""Id"" = @id", new { date, id });
                if (id <= 5)
                {
                    connection.Execute(@"UPDATE ""Editions"" SET ""ReleaseDate"" = @date WHERE ""BookId"" = @id", new { date, id });
                }
            }
        }

        [Test]
        public void missing_filter_should_return_only_monitored_books_without_owned_row_files()
        {
            WithRepository(sut =>
            {
                var ids = sut.GetBookIds(
                    includeUnmonitored: true,
                    mediaType: "ebook",
                    downloaded: null,
                    monitored: null,
                    missing: true);

                Assert.That(ids.OrderBy(id => id), Is.EqualTo(new[] { 1, 5 }));

                var buckets = sut.GetBookBuckets(
                    sortKey: "title",
                    sortDirection: "ASC",
                    includeUnmonitored: true,
                    mediaType: "ebook",
                    downloaded: null,
                    monitored: null,
                    missing: true);

                Assert.That(buckets.TotalCount, Is.EqualTo(2));
            });
        }

        [Test]
        public void missing_search_targets_should_snapshot_ids_grouped_by_local_author()
        {
            WithRepository(sut =>
            {
                var ebookTargets = sut.GetMissingBookSearchTargets(BookMediaType.Ebook, authorId: null);

                Assert.That(ebookTargets.Select(target => (target.AuthorId, target.BookId)),
                    Is.EqualTo(new[] { (10, 1) }));

                var scopedAudiobookTargets = sut.GetMissingBookSearchTargets(BookMediaType.Audiobook, authorId: 20);

                Assert.That(scopedAudiobookTargets.Select(target => (target.AuthorId, target.BookId)),
                    Is.EqualTo(new[] { (20, 7) }));
            });
        }

        [Test]
        public void cutoff_unmet_search_targets_should_reuse_cutoff_and_monitoring_semantics()
        {
            WithRepository(sut =>
            {
                var qualitiesBelowCutoff = new List<QualitiesBelowCutoff>
                {
                    new(501, ProfileType.Ebook, new[] { 1 }),
                    new(502, ProfileType.Ebook, new[] { 3 })
                };

                var ebookTargets = sut.GetCutoffUnmetSearchTargets(qualitiesBelowCutoff, BookMediaType.Ebook, authorId: null);
                Assert.That(ebookTargets.Select(target => (target.AuthorId, target.BookId)),
                    Is.EqualTo(new[] { (10, 3), (30, 8) }));

                var otherAuthorTargets = sut.GetCutoffUnmetSearchTargets(qualitiesBelowCutoff, BookMediaType.Ebook, authorId: 30);
                Assert.That(otherAuthorTargets.Select(target => (target.AuthorId, target.BookId)),
                    Is.EqualTo(new[] { (30, 8) }));
            });
        }

        [Test]
        public void calendar_filter_should_use_the_author_setting_for_the_book_media_side()
        {
            WithRepository(sut =>
            {
                var start = DateTime.UtcNow.AddDays(-2);
                var end = DateTime.UtcNow.AddDays(8);

                var allAuthors = sut.BooksBetweenDates(start, end, includeUnmonitored: false);
                Assert.That(allAuthors.Select(book => book.Id).OrderBy(id => id), Is.EqualTo(new[] { 1, 3, 4, 5, 7 }));

                var oneAuthor = sut.AuthorBooksBetweenDates(new Author { Id = 10 }, start, end, includeUnmonitored: false);
                Assert.That(oneAuthor.Select(book => book.Id).OrderBy(id => id), Is.EqualTo(new[] { 1, 3, 4, 5 }));
            });
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void wanted_and_missing_search_share_the_release_gate_for_pinned_and_automatic_editions(DatabaseType databaseType)
        {
            const int authorId = 99;
            var past = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var future = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var expected = new[] { 105, 108, 109, 110, 111, 101, 106, 113 };
            var expectedWanted = new[] { 110, 109, 111, 105, 108, 101, 106, 113 };

            WithRepository(databaseType, repository =>
            {
                var page = new PagingSpec<Book>
                {
                    Page = 1, PageSize = 4, SortKey = "releaseDate", SortDirection = SortDirection.Ascending
                };
                page.FilterExpressions.Add(book => book.AuthorId == authorId);
                var first = repository.BooksWithoutFiles(page);
                var firstTotal = first.TotalRecords;
                var firstIds = first.Records.Select(book => book.Id).ToArray();
                page.Page = 2;
                var second = repository.BooksWithoutFiles(page);

                var targets = repository.GetMissingBookSearchTargets(null, authorId);
                var wanted = repository.GetBookIds(true, wanted: true, ordered: true, sortKey: "releaseDate", sortDirection: "ASC");
                var wantedPage = repository.GetBooksPaged(0, 50, "releaseDate", "ASC", true, null, null, null, wanted: true);
                var jump = repository.GetBookBuckets("title", "ASC", true, null, null, null, wanted: true);

                Assert.Multiple(() =>
                {
                    Assert.That(firstTotal, Is.EqualTo(expected.Length), "Missing first page total");
                    Assert.That(firstIds, Is.EqualTo(expected.Take(4)), "Missing first page IDs");
                    Assert.That(second.TotalRecords, Is.EqualTo(expected.Length), "Missing second page total");
                    Assert.That(second.Records.Select(book => book.Id), Is.EqualTo(expected.Skip(4)), "Missing second page IDs");
                    Assert.That(targets.Select(target => target.BookId), Is.EquivalentTo(expected), "Missing Search IDs");
                    Assert.That(wanted.Where(id => id >= 101), Is.EqualTo(expectedWanted), "Books Wanted ordered IDs");
                    Assert.That(wantedPage.Records.Select(book => book.Id), Is.EqualTo(wanted), "Books Wanted page agrees with IDs");
                    Assert.That(wantedPage.TotalCount, Is.EqualTo(wanted.Count), "Books Wanted page total agrees with IDs");
                    Assert.That(jump.TotalCount, Is.EqualTo(wanted.Count), "Books Wanted bucket total agrees with IDs");
                });
            }, seed: connection =>
            {
                const int audio = (int)BookMediaType.Audiobook;
                const int ebook = (int)BookMediaType.Ebook;
                const int audioEdition = EditionReadingFormat.Audiobook;
                const int ebookEdition = EditionReadingFormat.Ebook;
                const int printEdition = EditionReadingFormat.Print;
                connection.Execute(@"
                    INSERT INTO ""Authors"" (""Id"", ""AudiobookMonitored"", ""AudiobookMonitorNewItems"", ""EbookMonitored"", ""EbookMonitorNewItems"", ""AudiobookQualityProfileId"", ""EbookQualityProfileId"")
                    VALUES (@authorId, TRUE, 1, TRUE, 1, 601, 501);
                    INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""AudiobookMonitored"", ""EbookMonitored"", ""ReleaseDate"", ""AnyEditionOk"")
                    VALUES
                        (101, @authorId, 'Alternate audio released', 'alternate audio released', @audio, TRUE, FALSE, @future, TRUE),
                        (102, @authorId, 'Future audio pin', 'future audio pin', @audio, TRUE, FALSE, @past, FALSE),
                        (103, @authorId, 'Earlier ebook only', 'earlier ebook only', @audio, TRUE, FALSE, @past, TRUE),
                        (104, @authorId, 'All audio forthcoming', 'all audio forthcoming', @audio, TRUE, FALSE, @past, TRUE),
                        (105, @authorId, 'Released audio pin', 'released audio pin', @audio, TRUE, FALSE, @future, FALSE),
                        (106, @authorId, 'Alternate ebook released', 'alternate ebook released', @ebook, FALSE, TRUE, @future, TRUE),
                        (107, @authorId, 'Earlier print only', 'earlier print only', @ebook, FALSE, TRUE, @past, TRUE),
                        (108, @authorId, 'Undated audio pin', 'undated audio pin', @audio, TRUE, FALSE, @past, FALSE),
                        (109, @authorId, 'Audio with selected print', 'audio with selected print', @audio, TRUE, FALSE, @future, TRUE),
                        (110, @authorId, 'Audio with selected ebook', 'audio with selected ebook', @audio, TRUE, FALSE, @future, TRUE),
                        (111, @authorId, 'Ebook with selected print', 'ebook with selected print', @ebook, FALSE, TRUE, @future, TRUE),
                        (112, @authorId, 'Future manually selected narrator', 'future manually selected narrator', @audio, TRUE, FALSE, @past, TRUE),
                        (113, @authorId, 'Future automatic narrator', 'future automatic narrator', @audio, TRUE, FALSE, @past, TRUE);
                    INSERT INTO ""Editions"" (""Id"", ""BookId"", ""Monitored"", ""ReadingFormatId"", ""ReleaseDate"")
                    VALUES
                        (1010, 101, TRUE, @audioEdition, @future), (1011, 101, FALSE, @audioEdition, @past),
                        (1020, 102, TRUE, @audioEdition, @future), (1021, 102, FALSE, @audioEdition, @past),
                        (1030, 103, TRUE, @audioEdition, @future), (1031, 103, FALSE, @ebookEdition, @past),
                        (1040, 104, TRUE, @audioEdition, @future), (1041, 104, FALSE, @audioEdition, @future),
                        (1050, 105, TRUE, @audioEdition, @past),
                        (1060, 106, TRUE, @ebookEdition, @future), (1061, 106, FALSE, @ebookEdition, @past),
                        (1070, 107, TRUE, @ebookEdition, @future), (1071, 107, FALSE, @printEdition, @past),
                        (1080, 108, TRUE, @audioEdition, NULL),
                        (1090, 109, TRUE, @printEdition, @past),
                        (1100, 110, TRUE, @ebookEdition, @past),
                        (1110, 111, TRUE, @printEdition, @past),
                        (1120, 112, TRUE, @audioEdition, @future), (1121, 112, FALSE, @audioEdition, @past),
                        (1130, 113, TRUE, @audioEdition, @future), (1131, 113, FALSE, @audioEdition, @past);
                    UPDATE ""Editions"" SET ""ManualAdd"" = TRUE WHERE ""Id"" IN (1120, 1121, 1131);",
                    new { authorId, audio, ebook, audioEdition, ebookEdition, printEdition, past, future });
            });
        }

        [Test]
        public void wanted_filter_should_apply_missing_filter_and_release_date_cutoff()
        {
            WithRepository(sut =>
            {
                var ids = sut.GetBookIds(
                    includeUnmonitored: true,
                    mediaType: "ebook",
                    downloaded: null,
                    monitored: null,
                    wanted: true);

                Assert.That(ids.OrderBy(id => id), Is.EqualTo(new[] { 1 }));

                var buckets = sut.GetBookBuckets(
                    sortKey: "title",
                    sortDirection: "ASC",
                    includeUnmonitored: true,
                    mediaType: "ebook",
                    downloaded: null,
                    monitored: null,
                    wanted: true);

                Assert.That(buckets.TotalCount, Is.EqualTo(1));
            });
        }

        [Test]
        public void missing_and_wanted_filters_should_honor_the_author_media_gate()
        {
            WithRepository(sut =>
            {
                var missingIds = sut.GetBookIds(
                    includeUnmonitored: true,
                    mediaType: "audiobook",
                    downloaded: null,
                    monitored: null,
                    missing: true);

                Assert.That(missingIds, Is.EqualTo(new[] { 7 }));

                var wantedIds = sut.GetBookIds(
                    includeUnmonitored: true,
                    mediaType: "audiobook",
                    downloaded: null,
                    monitored: null,
                    wanted: true);

                Assert.That(wantedIds, Is.EqualTo(new[] { 7 }));

                var missingBuckets = sut.GetBookBuckets(
                    sortKey: "title",
                    sortDirection: "ASC",
                    includeUnmonitored: true,
                    mediaType: "audiobook",
                    downloaded: null,
                    monitored: null,
                    missing: true);

                Assert.That(missingBuckets.TotalCount, Is.EqualTo(1));
            });
        }

        [Test]
        public void paged_books_should_sort_by_size_on_disk()
        {
            WithRepository(sut =>
            {
                var descending = sut.GetBooksPaged(
                    offset: 0,
                    pageSize: 100,
                    sortKey: "sizeOnDisk",
                    sortDirection: "DESC",
                    includeUnmonitored: true);

                // Every file attached through an edition contributes to its owning book's size.
                Assert.That(descending.Records.Select(book => book.Id),
                    Is.EqualTo(new[] { 8, 4, 3, 5, 7, 1, 6, 2 }));

                var ascending = sut.GetBooksPaged(
                    offset: 0,
                    pageSize: 100,
                    sortKey: "sizeOnDisk",
                    sortDirection: "ASC",
                    includeUnmonitored: true);

                Assert.That(ascending.Records.Select(book => book.Id),
                    Is.EqualTo(new[] { 5, 7, 1, 6, 2, 3, 4, 8 }));
            });
        }

        [Test]
        public void paged_size_sort_should_preserve_media_type_and_downloaded_filters()
        {
            WithRepository(sut =>
            {
                var ebooks = sut.GetBooksPaged(
                    offset: 0,
                    pageSize: 100,
                    sortKey: "sizeOnDisk",
                    sortDirection: "DESC",
                    includeUnmonitored: true,
                    mediaType: "ebook",
                    downloaded: null);

                Assert.That(ebooks.Records.Select(book => book.Id),
                    Is.EqualTo(new[] { 8, 4, 3, 5, 1, 2 }));

                var audiobooks = sut.GetBooksPaged(
                    offset: 0,
                    pageSize: 100,
                    sortKey: "sizeOnDisk",
                    sortDirection: "DESC",
                    includeUnmonitored: true,
                    mediaType: "audiobook",
                    downloaded: null);

                Assert.That(audiobooks.Records.Select(book => book.Id),
                    Is.EqualTo(new[] { 7, 6 }));

                var downloadedEbooks = sut.GetBooksPaged(
                    offset: 0,
                    pageSize: 100,
                    sortKey: "sizeOnDisk",
                    sortDirection: "DESC",
                    includeUnmonitored: true,
                    mediaType: "ebook",
                    downloaded: true);

                Assert.That(downloadedEbooks.Records.Select(book => book.Id),
                    Is.EqualTo(new[] { 8, 4, 3 }));
            });
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void library_filter_should_scope_books_and_full_footer_statistics(DatabaseType databaseType)
        {
            WithRepository(databaseType, sut =>
            {
                var ids = sut.GetBookIds(includeUnmonitored: false, library: true);
                Assert.That(ids.OrderBy(id => id), Is.EqualTo(new[] { 1, 3, 4, 5, 6, 7, 8, 9, 10 }));

                var page = sut.GetBooksPaged(0, 100, "id", "ASC", includeUnmonitored: false, mediaType: null,
                    downloaded: null, monitored: null, library: true);
                Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(ids.OrderBy(id => id)));
                Assert.That(page.TotalCount, Is.EqualTo(9));

                var smallPage = sut.GetBooksPaged(0, 2, "id", "ASC", includeUnmonitored: false, mediaType: null,
                    downloaded: null, monitored: null, library: true);
                Assert.That(smallPage.Records.Select(book => book.Id), Is.EqualTo(new[] { 1, 3 }));
                Assert.That(smallPage.TotalCount, Is.EqualTo(9), "the count should cover the complete filtered population");

                var buckets = sut.GetBookBuckets("title", "ASC", includeUnmonitored: false, mediaType: null,
                    downloaded: null, monitored: null, library: true);
                Assert.That(buckets.TotalCount, Is.EqualTo(9));
                AssertFooter(buckets.FooterStatistics, 9, 4, 7, 6, 4058);

                AssertMediaSide(sut, "ebook", new[] { 1, 3, 4, 5, 8, 10 }, 6, 3, 5, 5, 3158);
                AssertMediaSide(sut, "audiobook", new[] { 6, 7, 9 }, 3, 3, 2, 1, 900);

                var allIds = sut.GetBookIds(includeUnmonitored: true);
                Assert.That(allIds.OrderBy(id => id), Is.EqualTo(Enumerable.Range(1, 14)));
                Assert.That(sut.GetBookIds(includeUnmonitored: true, library: false).OrderBy(id => id), Is.EqualTo(allIds.OrderBy(id => id)));
                Assert.That(sut.GetBookIds(includeUnmonitored: true, library: null).OrderBy(id => id), Is.EqualTo(allIds.OrderBy(id => id)));

                var allPage = sut.GetBooksPaged(0, 100, "id", "ASC", includeUnmonitored: true);
                var falseLibraryPage = sut.GetBooksPaged(0, 100, "id", "ASC", includeUnmonitored: true,
                    mediaType: null, downloaded: null, monitored: null, library: false);
                var unspecifiedLibraryPage = sut.GetBooksPaged(0, 100, "id", "ASC", includeUnmonitored: true,
                    mediaType: null, downloaded: null, monitored: null, library: null);
                Assert.That(falseLibraryPage.Records.Select(book => book.Id), Is.EqualTo(allPage.Records.Select(book => book.Id)));
                Assert.That(falseLibraryPage.TotalCount, Is.EqualTo(allPage.TotalCount));
                Assert.That(unspecifiedLibraryPage.Records.Select(book => book.Id), Is.EqualTo(allPage.Records.Select(book => book.Id)));
                Assert.That(unspecifiedLibraryPage.TotalCount, Is.EqualTo(allPage.TotalCount));

                var allBuckets = sut.GetBookBuckets("title", "ASC", includeUnmonitored: true);
                var falseLibraryBuckets = sut.GetBookBuckets("title", "ASC", includeUnmonitored: true, mediaType: null, downloaded: null, monitored: null, library: false);
                var unspecifiedLibraryBuckets = sut.GetBookBuckets("title", "ASC", includeUnmonitored: true, mediaType: null, downloaded: null, monitored: null, library: null);
                Assert.That(falseLibraryBuckets.TotalCount, Is.EqualTo(allBuckets.TotalCount));
                Assert.That(unspecifiedLibraryBuckets.TotalCount, Is.EqualTo(allBuckets.TotalCount));
                AssertFooter(falseLibraryBuckets.FooterStatistics,
                    allBuckets.FooterStatistics.TotalBooks, allBuckets.FooterStatistics.AuthorCount,
                    allBuckets.FooterStatistics.MonitoredBooks, allBuckets.FooterStatistics.FileCount,
                    allBuckets.FooterStatistics.TotalFileSize);
                AssertFooter(unspecifiedLibraryBuckets.FooterStatistics,
                    allBuckets.FooterStatistics.TotalBooks, allBuckets.FooterStatistics.AuthorCount,
                    allBuckets.FooterStatistics.MonitoredBooks, allBuckets.FooterStatistics.FileCount,
                    allBuckets.FooterStatistics.TotalFileSize);
            }, includeLibraryRows: true);
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void downloaded_and_missing_filters_should_use_files_owned_by_the_book_row(DatabaseType databaseType)
        {
            WithRepository(databaseType, sut =>
            {
                var downloaded = sut.GetBookIds(includeUnmonitored: true, mediaType: "ebook", downloaded: true);
                Assert.That(downloaded, Is.EquivalentTo(new[] { 3, 4, 8, 10 }));
                var page = sut.GetBooksPaged(0, 100, "id", "ASC", true, "ebook", true);
                Assert.That(page.Records.Select(book => book.Id), Is.EquivalentTo(downloaded));
                var buckets = sut.GetBookBuckets("title", "ASC", true, "ebook", true);
                Assert.That(buckets.TotalCount, Is.EqualTo(downloaded.Count));
                Assert.That(buckets.FooterStatistics.FileCount, Is.EqualTo(5));
                Assert.That(sut.GetBookIds(true, "audiobook", true), Is.EquivalentTo(new[] { 9 }));
                Assert.That(sut.GetBookIds(true, "ebook", missing: true), Is.EquivalentTo(new[] { 1, 5 }));
            }, includeLibraryRows: true);
        }

        private static void AssertMediaSide(BookRepository repository, string mediaType, int[] expectedIds,
            int totalBooks, int authors, int monitoredBooks, int files, long totalFileSize)
        {
            var ids = repository.GetBookIds(includeUnmonitored: false, mediaType: mediaType, library: true);
            Assert.That(ids.OrderBy(id => id), Is.EqualTo(expectedIds), $"{mediaType} results should follow the book media enum");

            var page = repository.GetBooksPaged(0, 100, "id", "ASC", includeUnmonitored: false, mediaType: mediaType,
                downloaded: null, monitored: null, library: true);
            Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(expectedIds));
            Assert.That(page.TotalCount, Is.EqualTo(totalBooks));

            var buckets = repository.GetBookBuckets("title", "ASC", includeUnmonitored: false, mediaType: mediaType,
                downloaded: null, monitored: null, library: true);
            Assert.That(buckets.TotalCount, Is.EqualTo(totalBooks));
            AssertFooter(buckets.FooterStatistics, totalBooks, authors, monitoredBooks, files, totalFileSize);
        }

        private static void AssertFooter(BookFooterStatistics footer, int totalBooks, int authors,
            int monitoredBooks, int files, long totalFileSize)
        {
            Assert.That(footer.TotalBooks, Is.EqualTo(totalBooks));
            Assert.That(footer.AuthorCount, Is.EqualTo(authors));
            Assert.That(footer.MonitoredBooks, Is.EqualTo(monitoredBooks));
            Assert.That(footer.FileCount, Is.EqualTo(files));
            Assert.That(footer.TotalFileSize, Is.EqualTo(totalFileSize));
        }

        [Test]
        public void books_without_files_total_should_equal_the_distinct_books_the_page_lists()
        {
            WithRepository(sut =>
            {
                foreach (var mediaType in new BookMediaType?[] { BookMediaType.Ebook, BookMediaType.Audiobook, null })
                {
                    var spec = new PagingSpec<Book>
                    {
                        Page = 1,
                        PageSize = 100,
                        SortKey = "Books.Id",
                        SortDirection = SortDirection.Ascending
                    };
                    spec.FilterExpressions.Add(AuthorExtensions.GetBookMonitoringFilter(mediaType, monitored: true));

                    var result = sut.BooksWithoutFiles(spec);

                    Assert.That(result.Records, Is.Not.Empty, $"media type {mediaType}");
                    Assert.That(result.TotalRecords, Is.EqualTo(result.Records.Select(book => book.Id).Distinct().Count()), $"media type {mediaType}");
                }
            });
        }

        [Test]
        public void find_existing_should_return_partial_results_without_weakening_strict_get()
        {
            WithRepository(sut =>
            {
                Assert.That(
                    sut.FindExisting(new[] { 1, 999, 4 }).Select(book => book.Id).OrderBy(id => id),
                    Is.EqualTo(new[] { 1, 4 }));
                Assert.Throws<ApplicationException>(() => sut.Get(new[] { 1, 999, 4 }).ToList());
            });
        }

        [Test]
        public void bookshelf_author_counts_should_count_each_media_type_separately()
        {
            WithRepository(sut =>
            {
                var ebookCounts = sut.GetBookCountsByAuthor(BookMediaType.Ebook)
                    .OrderBy(count => count.AuthorId)
                    .Select(count => (count.AuthorId, count.BookCount));
                Assert.That(ebookCounts, Is.EqualTo(new[] { (10, 5), (30, 1) }));

                var audiobookCounts = sut.GetBookCountsByAuthor(BookMediaType.Audiobook)
                    .OrderBy(count => count.AuthorId)
                    .Select(count => (count.AuthorId, count.BookCount));
                Assert.That(audiobookCounts, Is.EqualTo(new[] { (10, 1), (20, 1) }));
            });
        }

        [Test]
        public void bookshelf_books_should_return_only_the_requested_authors_and_media_type()
        {
            WithRepository(sut =>
            {
                Assert.That(
                    sut.GetBooksByAuthorIds(new[] { 10, 20 }, BookMediaType.Audiobook).Select(book => book.Id).OrderBy(id => id),
                    Is.EqualTo(new[] { 6, 7 }));
                Assert.That(
                    sut.GetBooksByAuthorIds(new[] { 10, 30 }, BookMediaType.Ebook).Select(book => book.Id).OrderBy(id => id),
                    Is.EqualTo(new[] { 1, 2, 3, 4, 5, 8 }));
                Assert.That(sut.GetBooksByAuthorIds(new[] { 20 }, BookMediaType.Ebook), Is.Empty);
                Assert.That(sut.GetBooksByAuthorIds(Array.Empty<int>(), BookMediaType.Ebook), Is.Empty);
            });
        }

        [Test]
        public void cutoff_pages_and_total_count_books_instead_of_parts(
            [Values(DatabaseType.SQLite, DatabaseType.PostgreSQL)] DatabaseType databaseType,
            [Values(BookMediaType.Audiobook, BookMediaType.Ebook)] BookMediaType mediaType)
        {
            WithRepository(databaseType, repository =>
            {
                var profileId = mediaType == BookMediaType.Audiobook ? 601 : 501;
                var profileType = mediaType == BookMediaType.Audiobook ? ProfileType.Audiobook : ProfileType.Ebook;
                var qualities = new List<QualitiesBelowCutoff> { new(profileId, profileType, new[] { 1 }) };
                var page = repository.BooksWhereCutoffUnmet(new PagingSpec<Book> { Page = 1, PageSize = 5 }, qualities);
                Assert.That(page.TotalRecords, Is.EqualTo(1));
                Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(new[] { 3 }));
                Assert.That(page.TotalRecords, Is.LessThanOrEqualTo(5));
                qualities[0] = new QualitiesBelowCutoff(profileId, profileType, new[] { 1, 2 });
                page = repository.BooksWhereCutoffUnmet(new PagingSpec<Book> { Page = 2, PageSize = 1 }, qualities);
                Assert.That(page.TotalRecords, Is.EqualTo(2));
                Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(new[] { 4 }));
            }, seed: connection =>
            {
                connection.Execute("UPDATE \"Books\" SET \"MediaType\" = @media WHERE \"Id\" IN (3, 4)", new { media = (int)mediaType });
                for (var part = 1; part < 6; part++)
                {
                    connection.Execute(@"INSERT INTO ""BookFiles"" (""Id"", ""EditionId"", ""MediaType"", ""Size"", ""Quality"")
                        SELECT @id, ""EditionId"", ""MediaType"", ""Size"", ""Quality"" FROM ""BookFiles"" WHERE ""Id"" = 300", new { id = 300 + part });
                }
            });
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void cutoff_orders_by_selected_edition_release_date(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                var qualities = new List<QualitiesBelowCutoff> { new(501, ProfileType.Ebook, new[] { 1, 2 }) };
                var page = repository.BooksWhereCutoffUnmet(new PagingSpec<Book>
                {
                    Page = 1, PageSize = 5, SortKey = "releaseDate", SortDirection = SortDirection.Ascending
                }, qualities);

                Assert.Multiple(() =>
                {
                    Assert.That(page.TotalRecords, Is.EqualTo(2), "Cutoff Unmet total");
                    Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(new[] { 4, 3 }), "Cutoff Unmet displayed date order");
                });
            }, seed: connection => connection.Execute(@"
                UPDATE ""Books"" SET ""ReleaseDate"" = CASE WHEN ""Id"" = 3 THEN @past ELSE @future END WHERE ""Id"" IN (3, 4);
                UPDATE ""Editions"" SET ""ReleaseDate"" = CASE WHEN ""Id"" = 40 THEN @past ELSE @future END WHERE ""Id"" IN (30, 40);",
                new { past = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), future = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc) }));
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void cutoff_sort_on_child_table_falls_back_to_book_id(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                var qualities = new List<QualitiesBelowCutoff> { new(501, ProfileType.Ebook, new[] { 1, 2 }) };
                var page = repository.BooksWhereCutoffUnmet(new PagingSpec<Book>
                {
                    Page = 1, PageSize = 5, SortKey = "editions.title", SortDirection = SortDirection.Descending
                }, qualities);
                Assert.That(page.TotalRecords, Is.EqualTo(2));
                Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(new[] { 4, 3 }));
            }, seed: connection => connection.Execute("UPDATE \"Editions\" SET \"Title\" = CASE WHEN \"BookId\" = 3 THEN 'Zulu' ELSE 'Alpha' END"));
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void wanted_title_sort_files_by_the_selected_edition_title(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                var qualities = new List<QualitiesBelowCutoff> { new(501, ProfileType.Ebook, new[] { 1, 2 }) };
                foreach (var direction in new[] { SortDirection.Ascending, SortDirection.Descending })
                {
                    // The Wanted pages send books.title. "Mango" files under M after Kiwi, although its quote
                    // sorts first by raw edition title and its book title sorts first.
                    var ascending = direction == SortDirection.Ascending;
                    var cutoff = repository.BooksWhereCutoffUnmet(new PagingSpec<Book>
                    {
                        Page = 1, PageSize = 5, SortKey = "books.title", SortDirection = direction
                    }, qualities);
                    Assert.That(cutoff.Records.Select(book => book.Id), Is.EqualTo(ascending ? new[] { 4, 3 } : new[] { 3, 4 }), $"cutoff {direction}");
                    var missing = repository.BooksWithoutFiles(new PagingSpec<Book>
                    {
                        Page = 1, PageSize = 100, SortKey = "books.title", SortDirection = direction
                    });
                    Assert.That(missing.Records.Select(book => book.Id).Where(id => id is 1 or 2), Is.EqualTo(ascending ? new[] { 2, 1 } : new[] { 1, 2 }), $"missing {direction}");
                }
            }, seed: connection => connection.Execute(@"
                UPDATE ""Books"" SET ""Title"" = CASE WHEN ""Id"" IN (1, 3) THEN 'Able' ELSE 'Zeta' END WHERE ""Id"" IN (1, 2, 3, 4);
                UPDATE ""Editions"" SET ""Title"" = CASE WHEN ""BookId"" IN (1, 3) THEN '""Mango""' ELSE 'Kiwi' END WHERE ""BookId"" IN (1, 2, 3, 4);"));
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void paged_author_sort_uses_book_monitoring_and_preserves_order_and_totals(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                void AssertPages(string mediaType, bool? monitored, int[] expectedIds, string direction = "ASC")
                {
                    var includeUnmonitored = monitored.HasValue;
                    const int pageSize = 2;
                    var pageCount = (expectedIds.Length + pageSize - 1) / pageSize;
                    var pages = Enumerable.Range(0, pageCount + 1).Select(page => repository.GetBooksPaged(
                        offset: page * pageSize,
                        pageSize: pageSize,
                        sortKey: "authorTitle",
                        sortDirection: direction,
                        includeUnmonitored: includeUnmonitored,
                        mediaType: mediaType,
                        downloaded: null,
                        monitored: monitored)).ToList();

                    Assert.That(pages.Select(page => page.TotalCount), Is.All.EqualTo(expectedIds.Length));
                    Assert.That(pages.Select(page => page.Offset), Is.EqualTo(Enumerable.Range(0, pageCount + 1).Select(page => page * pageSize)));
                    Assert.That(pages.Select(page => page.PageSize), Is.All.EqualTo(pageSize));
                    Assert.That(pages.SelectMany(page => page.Records).Select(book => book.Id), Is.EqualTo(expectedIds));
                    Assert.That(pages[^1].Records, Is.Empty);

                    Assert.That(repository.GetBookIds(includeUnmonitored, mediaType, monitored: monitored), Is.EquivalentTo(expectedIds));
                    var buckets = repository.GetBookBuckets("authorTitle", direction, includeUnmonitored, mediaType, downloaded: null, monitored: monitored);
                    Assert.That(buckets.TotalCount, Is.EqualTo(expectedIds.Length));
                    Assert.That(buckets.FooterStatistics.TotalBooks, Is.EqualTo(expectedIds.Length));
                }

                // Paused authors still contribute monitored books. A monitored author does not
                // make their unmonitored books monitored. IDs 6 and 11 tie across the first page.
                AssertPages("audiobook", true, new[] { 7, 6, 11 });
                AssertPages("audiobook", true, new[] { 6, 11, 7 }, direction: "DESC");
                AssertPages("audiobook", false, new[] { 9 });
                AssertPages("ebook", true, new[] { 8, 10, 4, 3, 5, 1 });
                AssertPages("ebook", false, new[] { 2 });
                AssertPages(null, true, new[] { 8, 7, 10, 4, 3, 5, 1, 6, 11 });
                AssertPages(null, false, new[] { 9, 2 });
                AssertPages("audiobook", null, new[] { 7, 6, 11 });
            }, seed: connection => SeedAuthorSort(connection, databaseType));
        }

        [TestCase(DatabaseType.SQLite)]
        [TestCase(DatabaseType.PostgreSQL)]
        public void paged_author_sort_keeps_the_separate_missing_and_wanted_author_gate(DatabaseType databaseType)
        {
            WithRepository(databaseType, repository =>
            {
                void AssertPage(string mediaType, bool wanted, params int[] expectedIds)
                {
                    var page = repository.GetBooksPaged(0, 10, "authorTitle", "ASC",
                        includeUnmonitored: true, mediaType: mediaType, downloaded: null, monitored: null,
                        missing: !wanted, wanted: wanted);

                    Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(expectedIds));
                    Assert.That(page.TotalCount, Is.EqualTo(expectedIds.Length));
                }

                AssertPage("audiobook", false, 7);
                AssertPage("audiobook", true, 7);
                AssertPage("ebook", false, 5, 1);
                AssertPage("ebook", true, 1);
            }, seed: connection => SeedAuthorSort(connection, databaseType));
        }

        private static void SeedAuthorSort(IDbConnection connection, DatabaseType databaseType)
        {
            var enabled = databaseType == DatabaseType.PostgreSQL ? "TRUE" : "1";
            var disabled = databaseType == DatabaseType.PostgreSQL ? "FALSE" : "0";
            connection.Execute($@"
                UPDATE ""Authors"" SET ""Name"" = CASE ""Id"" WHEN 10 THEN 'Zulu' WHEN 20 THEN 'Alpha' ELSE 'ALPHA' END;
                UPDATE ""Authors"" SET ""SortName"" = ""Name"", ""SortNameLastFirst"" = ""Name"";

                INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""AudiobookMonitored"", ""EbookMonitored"", ""ReleaseDate"")
                VALUES
                    (9, 20, 'Unmonitored audio', 'unmonitored audio', @audiobook, {disabled}, {disabled}, @past),
                    (10, 20, 'Paused ebook', 'paused ebook', @ebook, {disabled}, {enabled}, @past),
                    (11, 10, 'Paused Audiobook', 'paused audiobook', @audiobook, {enabled}, {disabled}, @past);",
                new
                {
                    audiobook = (int)BookMediaType.Audiobook,
                    ebook = (int)BookMediaType.Ebook,
                    past = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                });
        }

        private static void WithRepository(Action<BookRepository> action)
        {
            WithRepository(DatabaseType.SQLite, action);
        }

        private static void WithRepository(DatabaseType databaseType, Action<BookRepository> action, bool includeLibraryRows = false, Action<IDbConnection> seed = null)
        {
            if (databaseType == DatabaseType.PostgreSQL)
            {
                WithPostgresRepository(action, includeLibraryRows, seed);
                return;
            }

            var databasePath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"book_index_filter_{Guid.NewGuid():N}.db");
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            try
            {
                using (var connection = new SqliteConnection(connectionString))
                {
                    connection.Open();
                    connection.Execute("PRAGMA journal_mode = MEMORY;");
                    connection.Execute("PRAGMA synchronous = OFF;");
                    CreateSchema(connection, databaseType);
                    SeedBooks(connection, databaseType);
                    seed?.Invoke(connection);
                    if (includeLibraryRows)
                    {
                        SeedLibraryFilterBooks(connection, databaseType);
                    }
                    book_filing_sort_keys.Backfill(connection, null, false);
                }

                var database = new Database("main", () =>
                {
                    var conn = new SqliteConnection(connectionString);
                    conn.Open();
                    return conn;
                });

                action(new BookRepository(new MainDatabase(database), new StubEventAggregator()));
            }
            finally
            {
                if (File.Exists(databasePath))
                {
                    File.Delete(databasePath);
                }
            }
        }

        private static void WithPostgresRepository(Action<BookRepository> action, bool includeLibraryRows, Action<IDbConnection> seed)
        {
            var adminConnectionString = Environment.GetEnvironmentVariable("CHAPTARR_TEST_POSTGRES_CONNECTION_STRING");
            if (string.IsNullOrWhiteSpace(adminConnectionString))
            {
                Assert.Ignore("Set CHAPTARR_TEST_POSTGRES_CONNECTION_STRING to exercise PostgreSQL book library filtering");
            }

            var schema = "book_index_filter_" + Guid.NewGuid().ToString("N");
            using (var admin = new NpgsqlConnection(adminConnectionString))
            {
                admin.Open();
                admin.Execute($"CREATE SCHEMA \"{schema}\"");
            }

            try
            {
                var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
                {
                    SearchPath = schema,
                    Pooling = false
                }.ConnectionString;

                using (var connection = new NpgsqlConnection(connectionString))
                {
                    connection.Open();
                    CreateSchema(connection, DatabaseType.PostgreSQL);
                    SeedBooks(connection, DatabaseType.PostgreSQL);
                    seed?.Invoke(connection);
                    if (includeLibraryRows)
                    {
                        SeedLibraryFilterBooks(connection, DatabaseType.PostgreSQL);
                    }
                    book_filing_sort_keys.Backfill(connection, null, true);
                }

                var database = new Database("book_index_filter_postgres", () =>
                {
                    var connection = new NpgsqlConnection(connectionString);
                    connection.Open();
                    return connection;
                });
                action(new BookRepository(new MainDatabase(database), new StubEventAggregator()));
            }
            finally
            {
                using var admin = new NpgsqlConnection(adminConnectionString);
                admin.Open();
                admin.Execute($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
            }
        }

        private static void CreateSchema(IDbConnection connection, DatabaseType databaseType)
        {
            var booleanType = databaseType == DatabaseType.PostgreSQL ? "BOOLEAN" : "INTEGER";
            var dateTimeType = databaseType == DatabaseType.PostgreSQL ? "TIMESTAMP" : "TEXT";
            connection.Execute($@"
                CREATE TABLE ""Authors"" (
                    ""Id"" INTEGER PRIMARY KEY,
                    ""Name"" TEXT NULL,
                    ""SortName"" TEXT NULL,
                    ""SortNameLastFirst"" TEXT NULL,
                    ""FilingSortName"" TEXT NULL,
                    ""AudiobookPath"" TEXT NULL,
                    ""EbookPath"" TEXT NULL,
                    ""AudiobookMonitored"" {booleanType} NULL,
                    ""AudiobookMonitorNewItems"" INTEGER NULL,
                    ""EbookMonitored"" {booleanType} NULL,
                    ""EbookMonitorNewItems"" INTEGER NULL,
                    ""AudiobookQualityProfileId"" INTEGER NULL,
                    ""EbookQualityProfileId"" INTEGER NULL
                );
            ");

            connection.Execute($@"
                CREATE TABLE ""Books"" (
                    ""Id"" INTEGER PRIMARY KEY,
                    ""AuthorId"" INTEGER NOT NULL,
                    ""Title"" TEXT NULL,
                    ""SortTitle"" TEXT NULL,
                    ""CleanTitle"" TEXT NULL,
                    ""MediaType"" INTEGER NOT NULL,
                    ""AudiobookMonitored"" {booleanType} NOT NULL,
                    ""EbookMonitored"" {booleanType} NOT NULL,
                    ""ReleaseDate"" {dateTimeType} NULL,
                    ""Added"" {dateTimeType} NULL,
                    ""AnyEditionOk"" {booleanType} NOT NULL DEFAULT TRUE,
                    ""DurationMinutes"" INTEGER NULL,
                    ""Ratings"" TEXT NULL
                );
                CREATE TABLE ""QualityProfiles"" (""Id"" INTEGER PRIMARY KEY, ""Name"" TEXT NULL);
            ");

            connection.Execute($@"
                CREATE TABLE ""Editions"" (
                    ""Title"" TEXT NULL,
                    ""SortTitle"" TEXT NULL,
                    ""Id"" INTEGER PRIMARY KEY,
                    ""BookId"" INTEGER NOT NULL,
                    ""Monitored"" {booleanType} NOT NULL,
                    ""ManualAdd"" {booleanType} NOT NULL DEFAULT FALSE,
                    ""ReleaseDate"" {dateTimeType} NULL,
                    ""Ratings"" TEXT NULL,
                    ""ReadingFormatId"" INTEGER NULL,
                    ""Narrator"" TEXT NULL,
                    ""NarratorNames"" TEXT NULL
                );
                CREATE UNIQUE INDEX ""IX_Editions_OneMonitoredPerBook"" ON ""Editions"" (""BookId"") WHERE ""Monitored"" = TRUE;
            ");

            connection.Execute(@"
                CREATE TABLE ""BookFiles"" (
                    ""Id"" INTEGER PRIMARY KEY,
                    ""EditionId"" INTEGER NOT NULL,
                    ""MediaType"" TEXT NULL,
                    ""Size"" INTEGER NOT NULL,
                    ""Quality"" TEXT NULL
                );
            ");
        }

        private static void SeedBooks(IDbConnection connection, DatabaseType databaseType)
        {
            var past = DateTime.UtcNow.AddDays(-1);
            var future = DateTime.UtcNow.AddDays(7);
            var oldRelease = DateTime.UtcNow.AddDays(-100);
            var trueValue = databaseType == DatabaseType.PostgreSQL ? "TRUE" : "1";
            var falseValue = databaseType == DatabaseType.PostgreSQL ? "FALSE" : "0";

            connection.Execute($@"
                INSERT INTO ""Authors"" (""Id"", ""AudiobookMonitored"", ""AudiobookMonitorNewItems"", ""EbookMonitored"", ""EbookMonitorNewItems"", ""AudiobookQualityProfileId"", ""EbookQualityProfileId"")
                VALUES
                    (10, {falseValue}, 1, {trueValue}, 1, 601, 501),
                    (20, {trueValue}, 2, {falseValue}, 1, 601, 501),
                    (30, {falseValue}, 1, {trueValue}, 1, 602, 502);
            ");

            connection.Execute($@"
                INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""AudiobookMonitored"", ""EbookMonitored"", ""ReleaseDate"")
                VALUES
                    (1, 10, 'Missing Now', 'missing now', @ebook, {falseValue}, {trueValue}, @past),
                    (2, 10, 'Unmonitored Missing', 'unmonitored missing', @ebook, {falseValue}, {falseValue}, @past),
                    (3, 10, 'Existing Ebook', 'existing ebook', @ebook, {falseValue}, {trueValue}, @past),
                    (4, 10, 'Audio Only File', 'audio only file', @ebook, {falseValue}, {trueValue}, @past),
                    (5, 10, 'Future Missing', 'future missing', @ebook, {falseValue}, {trueValue}, @future),
                    (6, 10, 'Paused Audiobook', 'paused audiobook', @audiobook, {trueValue}, {falseValue}, @past),
                    (7, 20, 'Future-Monitored Audiobook', 'future monitored audiobook', @audiobook, {trueValue}, {falseValue}, @past),
                    (8, 30, 'Different Profile Ebook', 'different profile ebook', @ebook, {falseValue}, {trueValue}, @oldRelease);
            ", new
            {
                audiobook = (int)BookMediaType.Audiobook,
                ebook = (int)BookMediaType.Ebook,
                past,
                future,
                oldRelease
            });

            connection.Execute($@"
                INSERT INTO ""Editions"" (""Id"", ""BookId"", ""Monitored"")
                VALUES
                    (10, 1, {trueValue}),
                    (11, 1, {falseValue}),
                    (20, 2, {trueValue}),
                    (30, 3, {trueValue}),
                    (40, 4, {trueValue}),
                    (50, 5, {trueValue}),
                    (60, 6, {trueValue}),
                    (70, 7, {trueValue}),
                    (80, 8, {trueValue}),
                    (81, 8, {falseValue});
            ");

            connection.Execute(@"
                INSERT INTO ""BookFiles"" (""Id"", ""EditionId"", ""MediaType"", ""Size"", ""Quality"")
                VALUES
                    (300, 30, 'ebook', 123, '{""quality"": 1, ""revision"": {}}'),
                    (400, 40, 'audiobook', 456, '{""quality"": 2, ""revision"": {}}'),
                    (800, 80, 'ebook', 789, '{""quality"": 3, ""revision"": {}}'),
                    (801, 81, 'ebook', 790, '{""quality"": 3, ""revision"": {}}');
            ");
        }

        private static void SeedLibraryFilterBooks(IDbConnection connection, DatabaseType databaseType)
        {
            var trueValue = databaseType == DatabaseType.PostgreSQL ? "TRUE" : "1";
            var falseValue = databaseType == DatabaseType.PostgreSQL ? "FALSE" : "0";

            connection.Execute($@"
                INSERT INTO ""Authors"" (""Id"", ""AudiobookMonitored"", ""AudiobookMonitorNewItems"", ""EbookMonitored"", ""EbookMonitorNewItems"", ""AudiobookQualityProfileId"", ""EbookQualityProfileId"")
                VALUES (40, {falseValue}, 1, {falseValue}, 1, 601, 501);
                INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""AudiobookMonitored"", ""EbookMonitored"", ""ReleaseDate"")
                VALUES
                    (9, 40, 'Unmonitored Audio File', 'unmonitored audio file', {(int)BookMediaType.Audiobook}, {falseValue}, {falseValue}, NULL),
                    (10, 40, 'Unmonitored Ebook File', 'unmonitored ebook file', {(int)BookMediaType.Ebook}, {falseValue}, {falseValue}, NULL),
                    (11, 40, 'Unmonitored Audio Empty', 'unmonitored audio empty', {(int)BookMediaType.Audiobook}, {falseValue}, {falseValue}, NULL),
                    (12, 40, 'Unmonitored Ebook Empty', 'unmonitored ebook empty', {(int)BookMediaType.Ebook}, {falseValue}, {falseValue}, NULL),
                    (13, 40, 'Wrong Side Audio Flag', 'wrong side audio flag', {(int)BookMediaType.Audiobook}, {falseValue}, {trueValue}, NULL),
                    (14, 40, 'Wrong Side Ebook Flag', 'wrong side ebook flag', {(int)BookMediaType.Ebook}, {trueValue}, {falseValue}, NULL);
                INSERT INTO ""Editions"" (""Id"", ""BookId"", ""Monitored"") VALUES (90, 9, {trueValue}), (100, 10, {trueValue}), (110, 11, {trueValue}), (120, 12, {trueValue});
                INSERT INTO ""BookFiles"" (""Id"", ""EditionId"", ""MediaType"", ""Size"", ""Quality"")
                VALUES
                    (900, 90, 'ebook', 900, NULL),
                    (1000, 100, 'audiobook', 1000, NULL);
            ");
        }
    }
}
