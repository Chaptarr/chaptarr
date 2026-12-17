using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Chaptarr.Api.V1.Author;
using Chaptarr.Api.V1.Books;
using Chaptarr.Api.V1.Calendar;
using Chaptarr.Core.Test.Common;
using Chaptarr.Http.ErrorManagement;
using Chaptarr.Http.REST;
using Chaptarr.Http.Middleware;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Config;
using NLog.Targets;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.AuthorStats;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Validation;
using LogLevel = NLog.LogLevel;
using MediaCoverModel = NzbDrone.Core.MediaCover.MediaCover;

using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Api
{
    [TestFixture]
    public class BookInventoryEditionQueriesFixture
    {
        [TestCase(false)]
        [TestCase(true)]
        public void edition_filing_order_agrees_across_pages_ids_and_buckets(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var dune = library.AddBook(BookMediaType.Audiobook, "dune", "Zulu work");
                var donde = library.AddBook(BookMediaType.Audiobook, "donde", "Alpha work");
                var punctuation = library.AddBook(BookMediaType.Audiobook, "punctuation", "Another work");
                var fallback = library.AddBook(BookMediaType.Audiobook, "fallback", "{Dagger}");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook", "Ebook");
                library.AddEdition(dune, "{dune}");
                library.AddEdition(dune, "Other Dune", monitored: false);
                library.AddEdition(donde, "¿Dónde Está Max?");
                library.AddEdition(punctuation, "!?");
                library.AddEdition(ebook, "Ebook");

                var repository = library.Repository;
                var ascending = new[] { punctuation.Id, fallback.Id, donde.Id, dune.Id };
                foreach (var direction in new[] { "ASC", "DESC" })
                {
                    var expected = direction == "ASC" ? ascending : ascending.Reverse().ToArray();
                    var ids = repository.GetBookIds(true, "audiobook", ordered: true, sortKey: "title", sortDirection: direction);
                    Assert.That(ids, Is.EqualTo(expected));
                    var buckets = repository.GetBookBuckets("title", direction, true, "audiobook");
                    Assert.That(buckets.Buckets["D"], Is.EqualTo(3));
                    Assert.That(buckets.CumulativeIndexes["D"], Is.EqualTo(direction == "ASC" ? 1 : 0));
                    Assert.That(buckets.Buckets["#"], Is.EqualTo(1));
                    var page = repository.GetBooksPaged(0, 4, "title", direction, true, "audiobook");
                    Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(expected));
                    Assert.That(repository.GetBooksPaged(1, 2, "title", direction, true, "audiobook").Records.Select(book => book.Id), Is.EqualTo(expected.Skip(1).Take(2)));
                    var beyond = repository.GetBooksPaged(int.MaxValue, 2, "title", direction, true, "audiobook");
                    Assert.That(beyond.TotalCount, Is.EqualTo(expected.Length));
                    Assert.That(beyond.Records, Is.Empty);
                }
                var duplicate = library.AddBook(BookMediaType.Audiobook, "dune-copy");
                library.AddEdition(duplicate, "DUNE");
                var authorOrder = ascending.Append(duplicate.Id).ToArray();
                Assert.That(repository.GetBookIds(true, "audiobook", ordered: true, sortKey: "authorTitle", sortDirection: "DESC"), Is.EqualTo(authorOrder));
                Assert.That(repository.GetBooksPaged(1, 2, "authorTitle", "DESC", true, "audiobook").Records.Select(book => book.Id), Is.EqualTo(authorOrder.Skip(1).Take(2)));
                Assert.That(repository.GetBookBuckets("authorTitle", "DESC", true, "audiobook").TotalCount, Is.EqualTo(authorOrder.Length));
                foreach (var direction in new[] { "ASC", "DESC" })
                {
                    var complete = repository.GetBookIds(true, "audiobook", ordered: true, sortKey: "title", sortDirection: direction);
                    Assert.That(complete.Where(id => id == dune.Id || id == duplicate.Id), Is.EqualTo(new[] { dune.Id, duplicate.Id }));
                    var start = complete.IndexOf(dune.Id);
                    Assert.That(repository.GetBooksPaged(start, 1, "title", direction, true, "audiobook").Records.Single().Id, Is.EqualTo(dune.Id));
                    Assert.That(repository.GetBooksPaged(start + 1, 1, "title", direction, true, "audiobook").Records.Single().Id, Is.EqualTo(duplicate.Id));
                }
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void list_sql_should_skip_chapters_but_leave_edition_detail_intact(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var book = library.AddBook(BookMediaType.Audiobook, "audio");
                var edition = library.AddEdition(book, "Selected");
                var detail = library.Editions.Get(edition.Id).ToResource();

                Assert.That(detail.Chapters.Single().Title, Is.EqualTo("Opening"));
                Assert.That(detail.ReviewCount, Is.EqualTo(42));

                // A mapped SELECT * would throw on the deliberately malformed JSON, even
                // if the caller subsequently discarded Chapters.
                using var connection = database.OpenConnection();
                connection.Execute(@"UPDATE ""Editions"" SET ""Chapters"" = 'not JSON' WHERE ""Id"" = @Id", new { edition.Id });
                var item = library.Editions.GetMonitoredEditionsForBookList(new[] { book.Id }).Single();

                Assert.Multiple(() =>
                {
                    Assert.That(item.Id, Is.EqualTo(edition.Id));
                    Assert.That(item.Chapters, Is.Empty);
                    Assert.That(item.ReviewCount, Is.EqualTo(detail.ReviewCount));
                    Assert.That(item.Title, Is.EqualTo(detail.Title));
                });
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void list_sql_should_not_hydrate_other_books_or_unmonitored_editions(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audio = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook");
                var noSelection = library.AddBook(BookMediaType.Ebook, "no-selection");
                var outside = library.AddBook(BookMediaType.Ebook, "outside");
                var selected = library.AddEdition(ebook, "Selected");
                var unwanted = new[]
                {
                    library.AddEdition(audio, "Audio").Id,
                    library.AddEdition(ebook, "Unmonitored", monitored: false).Id,
                    library.AddEdition(outside, "Outside request, same media").Id
                };

                // Ratings is intentionally still part of the projection. An unscoped
                // query that filters in memory cannot deserialize these rows successfully.
                using var connection = database.OpenConnection();
                foreach (var id in unwanted)
                {
                    connection.Execute(@"UPDATE ""Editions"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @id", new { id });
                }

                var ids = Enumerable.Range(10000, 1100).Append(ebook.Id).Append(noSelection.Id).Append(ebook.Id).ToArray();
                Assert.That(library.Editions.GetMonitoredEditionsForBookList(ids).Select(edition => edition.Id), Is.EqualTo(new[] { selected.Id }));
                Assert.That(library.Editions.GetMonitoredEditionsForBookList(Array.Empty<int>()), Is.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void list_json_should_match_legacy_for_native_and_both_facades(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audio = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook");
                var duplicate = library.AddBook(BookMediaType.Ebook, "ebook-copy");
                var noSelection = library.AddBook(BookMediaType.Ebook, "no-selection");
                var audioCopy = library.AddBook(BookMediaType.Audiobook, "audio-copy", monitored: true);
                library.AddAudiobookFile(library.AddEdition(audio, "Audio edition"));
                library.AddEdition(audioCopy, "Audio copy");
                var selected = library.AddEdition(ebook, "Ebook edition");
                library.AddEdition(duplicate, "Copy edition");
                library.AddEdition(noSelection, "Unmonitored edition", monitored: false);

                using (var connection = database.OpenConnection())
                {
                    connection.Execute(@"UPDATE ""Editions"" SET ""ProviderIds"" = @aliases WHERE ""Id"" = @Id",
                        new { aliases = "{\"edition\":[\"gr:12345\"]}", selected.Id });
                }
                library.AddEbookFile(selected);

                var old = library.CreateController(legacy: true);
                var reversed = library.CreateController(legacy: true, reverseScopedBooks: true);
                var current = library.CreateController(legacy: false);
                foreach (var (dialect, mediaType) in new[]
                {
                    ((string)null, (string)null), (null, "ebook"), (null, "audiobook"),
                    ("hc", "ebook"), ("hc", "audiobook"), ("gr", "ebook"), ("gr", "audiobook")
                })
                {
                    foreach (var controller in new[] { old, reversed, current })
                    {
                        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
                        if (dialect != null)
                        {
                            controller.HttpContext.Items[ReadarrFacadeContext.ItemKey] = new ReadarrFacadeContext(dialect, mediaType, "/" + mediaType);
                        }
                    }

                    foreach (var include in new[] { null, "author", "overview", "links", "all" })
                    {
                        var expected = old.GetBooks(null, null, null, mediaType: mediaType, include: include);
                        var actual = current.GetBooks(null, null, null, mediaType: mediaType, include: include);
                        // The unpaged scoped query has no SQL ordering contract. Compare every
                        // field and the multiplicity of local rows, not the incidental row order.
                        var context = $"{dialect ?? "native"}/{mediaType ?? "all"}: include={include}";
                        if (mediaType == null)
                        {
                            Assert.That(STJson.ToJson(actual), Is.EqualTo(STJson.ToJson(expected)), context);
                        }
                        else
                        {
                            var reverse = reversed.GetBooks(null, null, null, mediaType: mediaType, include: include);
                            Assert.That(reverse.Select(book => book.Id), Is.EqualTo(expected.Select(book => book.Id).Reverse()));
                            Assert.That(STJson.ToJson(actual.OrderBy(book => book.Id)), Is.EqualTo(STJson.ToJson(expected.OrderBy(book => book.Id))), context);
                            Assert.That(STJson.ToJson(reverse.OrderBy(book => book.Id)), Is.EqualTo(STJson.ToJson(expected.OrderBy(book => book.Id))), context);

                            var owned = mediaType == "ebook" ? ebook : audio;
                            var copy = mediaType == "ebook" ? duplicate : audioCopy;
                            var expectedIds = mediaType == "ebook"
                                ? new[] { ebook.Id, duplicate.Id, noSelection.Id }
                                : new[] { audio.Id, audioCopy.Id };
                            Assert.That(actual.Select(book => book.Id), Is.EquivalentTo(expectedIds));
                            foreach (var rows in new[] { actual, expected, reverse })
                            {
                                var ownedResource = rows.Single(book => book.Id == owned.Id);
                                var copyResource = rows.Single(book => book.Id == copy.Id);
                                Assert.That(ownedResource.HardcoverBookId, Is.EqualTo(copyResource.HardcoverBookId).And.EqualTo("hc:5001"));
                                Assert.That(ownedResource.Statistics.BookFileCount, Is.EqualTo(1));
                                Assert.That(copyResource.Statistics.BookFileCount, Is.Zero);
                                if (dialect != null)
                                {
                                    Assert.That(ownedResource.Statistics.PercentOfBooks, Is.EqualTo(100));
                                    Assert.That(copyResource.Statistics.PercentOfBooks, Is.Zero);
                                }
                            }
                        }
                        if (mediaType == "ebook")
                        {
                            Assert.That(actual.Select(book => book.Id), Does.Contain(noSelection.Id));
                            var resource = actual.Single(book => book.Id == ebook.Id);
                            Assert.That(resource.ReleaseDate, Is.EqualTo(selected.ReleaseDate));
                            Assert.That(resource.Statistics.BookFileCount, Is.EqualTo(1));
                            if (dialect != null)
                            {
                                Assert.That(resource.Statistics.PercentOfBooks, Is.EqualTo(100));
                            }

                            if (dialect == "gr")
                            {
                                Assert.That(resource.ForeignEditionId, Is.EqualTo("12345"));
                            }
                        }
                    }
                }
            });
        }

        [TestCase(false, BookMediaType.Ebook)]
        [TestCase(true, BookMediaType.Ebook)]
        [TestCase(false, BookMediaType.Audiobook)]
        [TestCase(true, BookMediaType.Audiobook)]
        public void scoped_list_skips_opposite_format_rows_regardless_of_root_configuration(bool postgres, BookMediaType media)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var format = media == BookMediaType.Ebook ? "ebook" : "audiobook";
                var opposite = media == BookMediaType.Ebook ? BookMediaType.Audiobook : BookMediaType.Ebook;
                var folder = media == BookMediaType.Ebook ? FolderType.Ebook : FolderType.Audiobook;
                var otherFolder = media == BookMediaType.Ebook ? FolderType.Audiobook : FolderType.Ebook;
                var outside = library.AddBook(opposite, "outside");
                using var connection = database.OpenConnection();
                void Poison(Book book) => connection.Execute(@"UPDATE ""Books"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @Id", new { book.Id });

                Poison(outside);
                var outsideEdition = library.AddEdition(outside, "Outside edition");
                connection.Execute(@"UPDATE ""Editions"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @Id", new { outsideEdition.Id });
                var mixed = library.CreateController(legacy: false);
                Assert.That(mixed.GetBooks(null, null, null, mediaType: format), Is.Empty);
                Assert.That(Assert.Throws<DataException>(() => library.CreateController(legacy: true).GetBooks(null, null, null, mediaType: format)).Message,
                    Does.Contain("Ratings"), "The old fully hydrated scan must fail on the discarded row.");
                Assert.That(Assert.Throws<DataException>(() => mixed.GetBooks(null, null, null)).Message, Does.Contain("Ratings"));

                var selected = library.AddBook(media, "selected");
                library.AddEdition(selected, "Selected edition");
                var compatible = library.CreateController(legacy: false, folderTypes: new[] { folder });
                Assert.That(compatible.GetBooks(null, null, null, mediaType: format).Single().Id, Is.EqualTo(selected.Id));
                Assert.That(mixed.GetBooks(null, null, null, mediaType: format).Single().Id, Is.EqualTo(selected.Id));

                var expected = STJson.ToJson(compatible.GetBooks(null, null, null, mediaType: format));
                foreach (var folders in new[] { Array.Empty<FolderType>(), new[] { otherFolder } })
                {
                    var unavailable = library.CreateController(legacy: false, folderTypes: folders);
                    Assert.That(STJson.ToJson(unavailable.GetBooks(null, null, null, mediaType: format)), Is.EqualTo(expected));
                    var page = (PagedBookApiResource)((OkObjectResult)unavailable.GetBooksPaged(
                        mediaType: format, includeUnmonitored: true).Result).Value;
                    Assert.That(page.Records.Select(book => book.Id), Is.EqualTo(new[] { selected.Id }));
                }

                Poison(selected);
                Assert.That(Assert.Throws<DataException>(() => compatible.GetBooks(null, null, null, mediaType: format)).Message, Does.Contain("Ratings"));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void formatless_and_author_scoped_lists_return_stored_books_without_a_root(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audio = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook");
                var unrelated = library.AddBook(BookMediaType.Ebook, "unrelated", authorId: library.AddAuthor("other-author", "hc:9002").Id);
                library.AddAudiobookFile(library.AddEdition(audio, "Audio edition"));
                library.AddEdition(audio, "Unmonitored edition", monitored: false);
                library.AddEdition(ebook, "Ebook edition");
                var controllers = library.CreateControllers(legacy: false);
                var noRoots = library.CreateController(legacy: false, folderTypes: Array.Empty<FolderType>());
                var expectedIds = new[] { audio.Id, ebook.Id, unrelated.Id };
                Assert.That(noRoots.GetBooks(null, null, null).Select(book => book.Id), Is.EquivalentTo(expectedIds));
                Assert.That(noRoots.GetBooks(null, null, null, mediaType: "all").Select(book => book.Id), Is.EquivalentTo(expectedIds));
                var invalid = Assert.Throws<BadRequestException>(() => controllers.Books.GetBooks(null, null, null, mediaType: "legacy-other"));
                Assert.That(StatusFor(invalid), Is.EqualTo(400));
                Assert.That(controllers.Books.GetBooks(audio.AuthorId, null, null, mediaType: " EBOOK ").Single().Id, Is.EqualTo(ebook.Id));
                Assert.That(controllers.Books.GetBooks(audio.AuthorId, null, null).Select(book => book.Id), Is.EquivalentTo(new[] { audio.Id, ebook.Id }));
                Assert.That(noRoots.GetBooks(audio.AuthorId, null, null, mediaType: "audiobook").Single().Id, Is.EqualTo(audio.Id));
                Assert.That(noRoots.GetBooks(audio.AuthorId, null, null, mediaType: "ebook").Single().Id, Is.EqualTo(ebook.Id));

                var rich = controllers.Service.GetBooksForDisplay(audio.AuthorId, "audiobook").Single();
                Assert.That(rich.Id, Is.EqualTo(audio.Id));
                Assert.That(rich.Editions.Count, Is.EqualTo(2));
                Assert.That(rich.Editions.All(edition => edition.Chapters.Single().Title == "Opening"), Is.True);
                Assert.That(rich.BookFiles.Count, Is.EqualTo(1));

                using var connection = database.OpenConnection();
                connection.Execute(@"UPDATE ""Books"" SET ""Ratings"" = 'not JSON' WHERE ""Id"" = @Id", new { audio.Id });
                foreach (var folders in new[] { Array.Empty<FolderType>(), new[] { FolderType.Ebook } })
                {
                    var unavailable = library.CreateController(legacy: false, folderTypes: folders);
                    Assert.That(Assert.Throws<DataException>(() => unavailable.GetBooks(audio.AuthorId, null, null, mediaType: "audiobook")).Message,
                        Does.Contain("Ratings"));
                    var missing = Assert.Throws<ModelNotFoundException>(() => unavailable.GetBooks(int.MaxValue, null, null, mediaType: "audiobook"));
                    Assert.That(StatusFor(missing), Is.EqualTo(404));
                }

                Assert.That(Assert.Throws<DataException>(() => controllers.Books.GetBooks(audio.AuthorId, null, null, mediaType: "audiobook")).Message,
                    Does.Contain("Ratings"));
            });

            static int StatusFor(Exception error)
            {
                var context = new DefaultHttpContext();
                using var body = new MemoryStream();
                context.Response.Body = body;
                context.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature { Error = error, Path = "/api/v1/book" });
                new ChaptarrErrorPipeline(LogManager.GetCurrentClassLogger()).HandleException(context).GetAwaiter().GetResult();
                return context.Response.StatusCode;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void list_should_log_prepared_resources_at_info_with_the_effective_media_type(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var audiobook = library.AddBook(BookMediaType.Audiobook, "audio");
                var ebook = library.AddBook(BookMediaType.Ebook, "ebook-owned");
                var unowned = library.AddBook(BookMediaType.Ebook, "ebook-unowned");
                library.AddEbookFile(library.AddEdition(ebook, "Owned edition"));

                using var logFactory = new LogFactory();
                var logTarget = new MemoryTarget { Layout = "${level}|${message}" };
                var config = new LoggingConfiguration();
                config.AddRule(LogLevel.Info, LogLevel.Fatal, logTarget);
                logFactory.Configuration = config;

                InvalidOperationException mappingFailure = null;
                var covers = Proxy<IMapCoversToLocal>((_, _) => mappingFailure == null ? null : throw mappingFailure);
                var controller = library.CreateController(legacy: false, logger: logFactory.GetLogger(nameof(BookController)), covers: covers);
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

                void AssertPrepared(string mediaType, string expectedScope, bool? monitored, params int[] expectedIds)
                {
                    logTarget.Logs.Clear();
                    var result = controller.GetBooks(null, null, null, mediaType: mediaType, monitored: monitored);
                    Assert.That(result.Select(book => book.Id), Is.EquivalentTo(expectedIds));
                    Assert.That(logTarget.Logs.Single(), Does.Match(
                        $@"^Info\|\[API-PERFORMANCE\] General book inventory prepared: mediaType={expectedScope}, resultCount={result.Count}, preparationMs=\d+$"));
                }

                AssertPrepared(null, "all", null, audiobook.Id, ebook.Id, unowned.Id);
                controller.HttpContext.Items[ReadarrFacadeContext.ItemKey] = new ReadarrFacadeContext("hc", "audiobook", "/audiobook");
                AssertPrepared("all", "all", null, audiobook.Id, ebook.Id, unowned.Id);
                AssertPrepared(" EBOOK ", "ebook", true, ebook.Id);

                logTarget.Logs.Clear();
                mappingFailure = new InvalidOperationException("Injected cover mapping failure");
                Assert.That(Assert.Throws<InvalidOperationException>(() => controller.GetBooks(null, null, null, mediaType: "ebook")), Is.SameAs(mappingFailure));
                Assert.That(logTarget.Logs, Is.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void unpaged_inventory_loads_series_once_for_the_books_it_returns(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var (first, second, unlinked) = library.AddSeriesInventory();
                var seriesReads = new List<int[]>();
                var controller = library.CreateController(legacy: false, seriesReads: seriesReads);
                var expectedIds = library.CatalogIds(BookMediaType.Audiobook);

                var result = controller.GetBooks(null, null, null, mediaType: "audiobook");

                Assert.That(result.Select(book => book.Id), Is.EquivalentTo(expectedIds));
                Assert.That(result.Single(book => book.Id == first.Id).SeriesTitle, Is.EqualTo("Beta #1; Alpha #2"));
                Assert.That(result.Single(book => book.Id == second.Id).SeriesTitle, Is.EqualTo("Alpha #3"));
                Assert.That(result.Single(book => book.Id == unlinked.Id).SeriesTitle, Is.Empty);
                Assert.That(seriesReads.Single(), Is.EqualTo(result.Select(book => book.Id)));

                seriesReads.Clear();
                Assert.That(controller.GetBooks(null, null, null, mediaType: "ebook", monitored: true), Is.Empty);
                Assert.That(seriesReads, Is.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void paged_inventory_loads_final_page_series_once_and_keeps_footer_totals(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var (first, second, unlinked) = library.AddSeriesInventory();
                var seriesReads = new List<int[]>();
                var controller = library.CreateController(legacy: false, seriesReads: seriesReads);

                PagedBookApiResource LoadPage(int offset)
                {
                    seriesReads.Clear();
                    var result = controller.GetBooksPaged(offset, pageSize: 2, sortKey: "title",
                        sortDirection: "ASC", includeUnmonitored: true, mediaType: "audiobook", include: "author");
                    var page = (PagedBookApiResource)((OkObjectResult)result.Result).Value;
                    Assert.That((page.TotalCount, page.Offset, page.PageSize), Is.EqualTo((3, offset, 2)));
                    return page;
                }

                var firstPage = LoadPage(0);
                Assert.That(firstPage.Records.Select(book => book.Id), Is.EqualTo(new[] { first.Id, second.Id }),
                    "Equal title sort keys must still be ordered by ID.");
                Assert.That(firstPage.Records.Select(book => book.SeriesTitle), Is.EqualTo(new[] { "Beta #1; Alpha #2", "Alpha #3" }));
                Assert.That(firstPage.Records[0].Statistics.BookFileCount, Is.EqualTo(1));
                Assert.That(seriesReads.Single(), Is.EqualTo(new[] { first.Id, second.Id }));

                var secondPage = LoadPage(2);
                Assert.That(secondPage.Records.Single().Id, Is.EqualTo(unlinked.Id));
                Assert.That(secondPage.Records.Single().SeriesTitle, Is.Empty);
                Assert.That(seriesReads.Single(), Is.EqualTo(new[] { unlinked.Id }));

                var emptyPage = LoadPage(4);
                Assert.That(emptyPage.Records, Is.Empty);
                Assert.That(seriesReads, Is.Empty);

                var footerResult = controller.GetBookBuckets(includeUnmonitored: true, sortKey: "title",
                    sortDirection: "ASC", mediaType: "audiobook");
                var footer = (BookBucketResource)((OkObjectResult)footerResult.Result).Value;
                Assert.That(footer.TotalCount, Is.EqualTo(3));
                Assert.That(footer.FooterStatistics.TotalBooks, Is.EqualTo(3));
                Assert.That(footer.FooterStatistics.AuthorCount, Is.EqualTo(1));
                Assert.That(footer.FooterStatistics.MonitoredBooks, Is.EqualTo(1));
                Assert.That(footer.FooterStatistics.FileCount, Is.EqualTo(1));
                Assert.That(footer.FooterStatistics.TotalFileSize, Is.EqualTo(123));
                Assert.That(seriesReads, Is.Empty);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void inventory_http_uses_request_local_author_snapshots_without_changing_the_wire(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database => CheckInventoryHttp(database).GetAwaiter().GetResult());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void shelf_loads_counts_and_only_the_requested_author_books_for_the_format(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var first = library.AddBook(BookMediaType.Audiobook, "shelf-first");
                library.AddAudiobookFile(library.AddEdition(first, "First selected edition"));
                library.AddEdition(first, "Unselected edition", monitored: false);
                library.AddBook(BookMediaType.Audiobook, "shelf-second");
                var other = library.AddAuthor("Other shelf author", "hc:9002");
                library.AddBook(BookMediaType.Audiobook, "shelf-other", authorId: other.Id);
                var ebook = library.AddBook(BookMediaType.Ebook, "shelf-ebook");
                var controller = library.CreateController(legacy: false, folderTypes: Array.Empty<FolderType>());

                var counts = controller.GetBookshelfAuthors("audiobook").Value;
                Assert.That(counts.Select(row => (row.AuthorId, row.BookCount)), Is.EquivalentTo(new[] { (first.AuthorId, 2), (other.Id, 1) }));
                var ebooks = controller.GetBookshelfBooks(new List<int> { first.AuthorId }, "ebook").Value;
                Assert.That(ebooks.Select(book => book.Id), Is.EqualTo(new[] { ebook.Id }));

                var authors = Enumerable.Repeat(first.AuthorId, 2).Concat(Enumerable.Range(10000, 99)).ToList();
                var books = controller.GetBookshelfBooks(authors, "audiobook").Value;
                Assert.That(books.Count, Is.EqualTo(2));
                Assert.That(books.All(book => book.AuthorId == first.AuthorId && book.MediaType == "audiobook"), Is.True);
                var selected = books.Single(book => book.Id == first.Id);
                Assert.That(selected.Title, Is.EqualTo("First selected edition"));
                Assert.That(selected.Statistics.BookFileCount, Is.EqualTo(1));
                Assert.That(selected.HasFiles, Is.True);
                Assert.That(selected.Links, Is.Null);
                Assert.That(selected.Overview, Is.Null);
                Assert.That(controller.GetBookshelfBooks(null, "audiobook").Result, Is.TypeOf<BadRequestObjectResult>());
                Assert.That(controller.GetBookshelfBooks(Enumerable.Range(1, 101).ToList(), "ebook").Result, Is.TypeOf<BadRequestObjectResult>());
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void paged_http_enforces_the_documented_page_size_limit(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database => CheckPageSizeHttp(database).GetAwaiter().GetResult());
        }

        private static async Task CheckPageSizeHttp(IMainDatabase database)
        {
            var library = new Library(database);
            var book = library.AddBook(BookMediaType.Audiobook, "paged");
            library.AddEdition(book, "Edition");
            await using var app = CreateInventoryHttpHost(library, library.CreateAuthorService());
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(address) };

            foreach (var size in new[] { 1, 500 })
            {
                using var page = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/book/paged?pageSize={size}&includeUnmonitored=true"));
                Assert.That(page.RootElement.GetProperty("pageSize").GetInt32(), Is.EqualTo(size));
            }

            foreach (var size in new[] { 0, 501, 1000 })
            {
                using var response = await client.GetAsync($"/api/v1/book/paged?pageSize={size}");
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"pageSize={size}");
            }
        }

        private static WebApplication CreateInventoryHttpHost(Library library, IAuthorService authors, ConcurrentQueue<object> observed = null)
        {
            var host = WebApplication.CreateSlimBuilder();
            host.Logging.ClearProviders();
            host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            host.Services.AddCors(options => options.AddPolicy("ApiCorsPolicy", policy => policy.AllowAnyOrigin()));
            host.Services.AddControllers(options =>
                {
                    options.ReturnHttpNotAcceptable = true;
                    if (observed != null)
                    {
                        options.Filters.Add(new ObserveResources(observed));
                    }
                })
                .AddApplicationPart(typeof(BookController).Assembly)
                .AddJsonOptions(options => STJson.ApplySerializerSettings(options.JsonSerializerOptions))
                .AddControllersAsServices();
            host.Services.AddTransient(_ => library.CreateController(legacy: false, authors: authors));
            host.Services.AddTransient(_ => library.CreateControllers(legacy: false, authors: authors).Calendar);
            var app = host.Build();
            app.UseMiddleware<ServarrMediaTypeScopeMiddleware>();
            app.UseRouting();
            app.UseCors();
            app.MapControllers();
            return app;
        }

        private static async Task CheckInventoryHttp(IMainDatabase database)
        {
            var library = new Library(database);
            var (first, second, _) = library.AddSeriesInventory();
            library.AddBook(BookMediaType.Ebook, "second-ebook");
            library.AddBook(BookMediaType.Audiobook, "another-author", authorId: library.AddAuthor("another-author", "hc:9002").Id);
            var authors = library.CreateAuthorService();
            var author = authors.GetAuthor(first.AuthorId);
            author.Images = new List<MediaCoverModel> { new (MediaCoverTypes.Poster, "https://example.test/author.jpg") };
            author.GoodreadsAuthorId = "gr:9011";
            author.AudiobookQualityProfileId = 1;
            author.EbookQualityProfileId = 2;
            authors.UpdateAuthor(author);

            var observed = new ConcurrentQueue<object>();
            await using var app = CreateInventoryHttpHost(library, authors, observed);
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(address) };
            var json = app.Services.GetRequiredService<IOptions<MvcOptions>>().Value.OutputFormatters
                .OfType<SystemTextJsonOutputFormatter>().Single().SerializerOptions;

            async Task<T> Compare<T>(string route, T expected, bool unorderedInventory = false)
            {
                var body = await client.GetStringAsync(route);
                var expectedBody = JsonSerializer.Serialize(expected, json);
                if (unorderedInventory)
                {
                    using var actualJson = JsonDocument.Parse(body);
                    using var expectedJson = JsonDocument.Parse(expectedBody);
                    static IEnumerable<string> OrderedRows(JsonDocument document) => document.RootElement.EnumerateArray()
                        .OrderBy(row => row.GetProperty("id").GetInt32()).Select(row => row.GetRawText());
                    Assert.That(OrderedRows(actualJson), Is.EqualTo(OrderedRows(expectedJson)), route);
                }
                else
                {
                    Assert.That(body, Is.EqualTo(expectedBody), route);
                }
                Assert.That(observed.TryDequeue(out var actual), Is.True, route);
                return (T)actual;
            }

            var direct = library.CreateController(legacy: true, authors: authors);
            List<BookResource> ExpectedInventory(string mediaType = null, string include = null, string dialect = null, string path = null)
            {
                direct.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
                var facade = dialect == null ? null : new ReadarrFacadeContext(dialect, mediaType, path);
                if (facade != null)
                {
                    direct.HttpContext.Items[ReadarrFacadeContext.ItemKey] = facade;
                }

                // Do not invoke the inventory resolver to build the wire oracle.
                var expected = direct.GetBooks(null, null, null, mediaType: mediaType, include: include == "all" ? "overview,links" : null);
                if (include is "all" or "author")
                {
                    var catalog = authors.GetAllAuthors().ToDictionary(item => item.Id);
                    foreach (var book in expected)
                    {
                        var authorModel = catalog[book.AuthorId];
                        book.Author = authorModel.ToResource(facade);
                        book.AuthorTitle = $"{authorModel.SortNameLastFirst} {book.Title}";
                    }
                }

                return expected;
            }

            List<BookResource> native = null;
            foreach (var (path, dialect, format, id, quality) in new[]
            {
                ("", (string)null, (string)null, "hc:9001", (int?)null),
                ("/audiobook", "hc", "audiobook", "9001", (int?)1),
                ("/ebook", "hc", "ebook", "9001", (int?)2),
                ("/readarr/gr/ebook", "gr", "ebook", "9011", (int?)2)
            })
            {
                var query = dialect == null && format != null ? "&mediaType=" + format : "";
                var inventory = await Compare(path + "/api/v1/book?include=all" + query, ExpectedInventory(format, "all", dialect, path), unorderedInventory: format != null);
                var sameAuthor = inventory.Where(book => book.AuthorId == first.AuthorId).Select(book => book.Author).ToList();
                Assert.That(sameAuthor.Count, Is.GreaterThan(1));
                Assert.That(sameAuthor, Is.All.SameAs(sameAuthor[0]));
                Assert.That(sameAuthor[0].ForeignAuthorId, Is.EqualTo(id));
                Assert.That(sameAuthor[0].QualityProfileId, Is.EqualTo(quality));
                Assert.That(sameAuthor[0].Images.Single().Url, Is.EqualTo("https://example.test/author.jpg"));
                if (dialect == null)
                {
                    native = inventory;
                    Assert.That(native.Single(book => book.AuthorId != first.AuthorId).Author, Is.Not.SameAs(sameAuthor[0]));
                    var repeated = await Compare("/api/v1/book?include=all", ExpectedInventory(include: "all"));
                    Assert.That(repeated.Single(book => book.Id == first.Id).Author, Is.Not.SameAs(sameAuthor[0]));
                }
            }

            var omitted = await Compare("/api/v1/book", ExpectedInventory());
            Assert.That(omitted.All(book => book.Author == null), Is.True);

            var saved = authors.GetAuthor(first.AuthorId);
            var previous = native.Single(book => book.Id == first.Id).Author;
            saved.Name = "Updated by the next request";
            saved.SortNameLastFirst = "Name, Updated";
            authors.UpdateAuthor(saved);
            var updated = await Compare("/api/v1/book?mediaType=audiobook&include=author", ExpectedInventory("audiobook", "author"), unorderedInventory: true);
            var revised = updated.Single(book => book.Id == first.Id);
            Assert.That(revised.Author, Is.Not.SameAs(previous));
            Assert.That(previous.AuthorName, Is.EqualTo("Fixture Author"));
            Assert.That(revised.Author.AuthorName, Is.EqualTo(saved.Name));
            Assert.That(revised.AuthorTitle, Does.StartWith(saved.SortNameLastFirst + " "));

            var paged = library.CreateController(legacy: false, authors: authors);
            var page = (PagedBookApiResource)((OkObjectResult)paged.GetBooksPaged(
                includeUnmonitored: true, mediaType: "audiobook", sortKey: "title", include: "author").Result).Value;
            var actualPage = await Compare("/api/v1/book/paged?includeUnmonitored=true&mediaType=audiobook&sortKey=title&include=author", page);
            AssertDetached(actualPage.Records);

            var calendar = library.CreateControllers(legacy: false).Calendar;
            calendar.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            var start = new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var end = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var actualCalendar = await Compare("/api/v1/calendar?start=2019-01-01&end=2022-01-01&unmonitored=true&includeAuthor=true",
                calendar.GetCalendar(start, end, unmonitored: true, includeAuthor: true));
            AssertDetached(actualCalendar);

            void AssertDetached(List<BookResource> resources)
            {
                var a = resources.Single(book => book.Id == first.Id).Author;
                var b = resources.Single(book => book.Id == second.Id).Author;
                Assert.That(a, Is.Not.Null);
                Assert.That(b, Is.Not.Null.And.Not.SameAs(a));
            }
        }

        [Test]
        public void book_mapping_uses_the_same_author_snapshot_for_the_sort_title_and_nested_author()
        {
            var options = BookResourceMappingOptions.Lean(includeAuthor: true);
            var author = new Author { Id = 7, Name = "Persisted author" };
            var book = new Book { Title = "Book", Author = author };
            var snapshot = book.ToResource(options).Author;
            Assert.That(snapshot.SortNameLastFirst, Is.Null);
            author.UseMetadataFrom(new Author { Name = author.Name, SortNameLastFirst = "Updated sort name" });
            Assert.That(author.SortNameLastFirst, Is.EqualTo("Updated sort name"));
            options.ResolveAuthor = candidate => ReferenceEquals(candidate, author)
                ? snapshot
                : throw new AssertionException("Resolved a different author");

            var mapped = book.ToResource(options);
            Assert.That(mapped.Author, Is.SameAs(snapshot));
            Assert.That(mapped.AuthorTitle, Is.EqualTo(" " + mapped.Title));

            options.ResolveAuthor = _ => throw new AssertionException("Resolved an excluded or missing author");
            options.IncludeAuthor = false;
            Assert.That(book.ToResource(options).Author, Is.Null);

            options.IncludeAuthor = true;
            book.Author = null;
            Assert.That(book.ToResource(options).Author, Is.Null);
            options.ResolveAuthor = null;
            book.Author = new Author { Name = "Unsaved author" };
            Assert.That(book.ToResource(options).Author.AuthorName, Is.EqualTo("Unsaved author"));
        }

        private sealed class ObserveResources(ConcurrentQueue<object> responses) : IResultFilter
        {
            public void OnResultExecuting(ResultExecutingContext context)
            {
                if (context.Result is ObjectResult result)
                {
                    responses.Enqueue(result.Value);
                }
            }

            public void OnResultExecuted(ResultExecutedContext context)
            {
            }
        }

        private sealed class LegacyListBookRepository(IMainDatabase database, IEventAggregator events, bool reverse) : BookRepository(database, events), IBookRepository
        {
            List<Book> IBookRepository.GetBooksByMediaType(BookMediaType mediaType)
            {
                var books = All().Where(book => book.MediaType == mediaType).ToList();
                if (reverse)
                {
                    books.Reverse();
                }

                return books;
            }
        }

        private sealed class Library
        {
            private readonly IMainDatabase _database;
            private readonly Logger _logger = LogManager.GetCurrentClassLogger();
            private readonly IEventAggregator _events = Proxy<IEventAggregator>((_, _) => null);
            private readonly AuthorRepository _authors;
            private readonly BookRepository _books;
            private readonly Author _author;
            internal readonly EditionRepository Editions;

            public Library(IMainDatabase database)
            {
                _database = database;
                _authors = new AuthorRepository(database, _events, _logger);
                _books = new BookRepository(database, _events);
                Editions = new EditionRepository(database, _events);
                _author = _authors.Insert(new Author
                {
                    Name = "Fixture Author", CleanName = "fixtureauthor", SortNameLastFirst = "Author, Fixture",
                    TitleSlug = "fixture-author", Path = "/fixtures", Added = DateTime.UtcNow, HardcoverAuthorId = "hc:9001"
                });
            }

            public Author AddAuthor(string name, string providerId) => _authors.Insert(new Author
            {
                Name = name, CleanName = name, SortNameLastFirst = name, TitleSlug = name, Path = "/fixtures/" + name,
                Added = DateTime.UtcNow, HardcoverAuthorId = providerId
            });

            public AuthorService CreateAuthorService() => new AuthorService(_authors, _events, null, null, null,
                new CacheManager(), _books, null, _logger, null, null, null, _database,
                new ProviderAliasService(new ProviderAliasRepository(_database, _events)));

            public Book AddBook(BookMediaType media, string slug, string title = null, bool monitored = false, int? authorId = null) => _books.Insert(new Book
            {
                AuthorId = authorId ?? _author.Id, Title = title ?? slug, CleanTitle = title ?? slug, TitleSlug = slug, HardcoverBookId = "hc:5001",
                MediaType = media, Added = DateTime.UtcNow, ReleaseDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Overview = "Book overview", AnyEditionOk = true, AudiobookMonitored = media == BookMediaType.Audiobook && monitored
            });

            public BookRepository Repository => _books;

            public int[] CatalogIds(BookMediaType mediaType) => _books.All().Where(book => book.MediaType == mediaType).Select(book => book.Id).ToArray();

            public (Book First, Book Second, Book Unlinked) AddSeriesInventory()
            {
                var first = AddBook(BookMediaType.Audiobook, "first", "Shared title", monitored: true);
                var outside = AddBook(BookMediaType.Ebook, "other-format");
                var second = AddBook(BookMediaType.Audiobook, "second", "Shared title");
                var unlinked = AddBook(BookMediaType.Audiobook, "last", "Zebra");
                var edition = AddEdition(first, first.Title);
                AddFile(edition, "audiobook", "m4b");
                AddEdition(second, second.Title);

                var links = new SeriesBookLinkRepository(_database, _events);
                var series = new SeriesRepository(_database, _events, links, _logger);
                var alpha = series.Insert(new Series { Title = "Alpha", TitleSlug = "alpha", MediaType = first.MediaType, GoodreadsSeriesId = "gr:401" });
                var beta = series.Insert(new Series { Title = "Beta", TitleSlug = "beta", MediaType = first.MediaType, GoodreadsSeriesId = "gr:402" });
                var other = series.Insert(new Series { Title = "Other format", TitleSlug = "other", MediaType = outside.MediaType, GoodreadsSeriesId = "gr:403" });
                links.Insert(new SeriesBookLink { BookId = first.Id, SeriesId = alpha.Id, Position = "2" });
                links.Insert(new SeriesBookLink { BookId = first.Id, SeriesId = beta.Id, Position = "1" });
                links.Insert(new SeriesBookLink { BookId = second.Id, SeriesId = alpha.Id, Position = "3" });
                links.Insert(new SeriesBookLink { BookId = outside.Id, SeriesId = other.Id, Position = "1" });
                return (first, second, unlinked);
            }

            public Edition AddEdition(Book book, string title, bool monitored = true) => Editions.Insert(new Edition
            {
                BookId = book.Id, Title = title, TitleSlug = book.TitleSlug + "-" + title,
                ForeignEditionId = "hc:edition:" + book.Id, HardcoverEditionId = book.Id.ToString(),
                Monitored = monitored, ReleaseDate = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Overview = "Edition overview", PageCount = 101, ReviewCount = 42,
                Chapters = new List<EditionChapter> { new EditionChapter { Title = "Opening" } },
                NarratorNames = new List<string> { "Fixture Narrator" }
            });

            public void AddEbookFile(Edition edition) => AddFile(edition, "ebook", "epub");
            public void AddAudiobookFile(Edition edition) => AddFile(edition, "audiobook", "m4b");

            private void AddFile(Edition edition, string mediaType, string extension) => new MediaFileRepository(_database, _events).Insert(new BookFile
            {
                EditionId = edition.Id, Path = "/fixtures/owned." + extension, Size = 123, MediaType = mediaType,
                DateAdded = DateTime.UtcNow, Modified = DateTime.UtcNow, Quality = new QualityModel(), MediaInfo = new MediaInfoModel()
            });

            public BookController CreateController(bool legacy, Logger logger = null, IMapCoversToLocal covers = null,
                List<int[]> seriesReads = null, IAuthorService authors = null, FolderType[] folderTypes = null, bool reverseScopedBooks = false)
                => CreateControllers(legacy, logger, covers, seriesReads, authors, folderTypes, reverseScopedBooks).Books;

            public (BookController Books, CalendarController Calendar, BookService Service) CreateControllers(bool legacy, Logger logger = null,
                IMapCoversToLocal covers = null, List<int[]> seriesReads = null, IAuthorService authors = null,
                FolderType[] folderTypes = null, bool reverseScopedBooks = false)
            {
                authors ??= Proxy<IAuthorService>((method, args) => method.Name switch
                {
                    nameof(IAuthorService.GetAllAuthors) => _authors.All().ToList(),
                    nameof(IAuthorService.GetAuthor) => _authors.Get((int)args[0]),
                    nameof(IAuthorService.GetExistingAuthors) => _authors.FindExisting((IEnumerable<int>)args[0]),
                    _ => throw new AssertionException(method.Name)
                });
                var roots = Proxy<IRootFolderService>((method, _) => method.Name == nameof(IRootFolderService.All)
                    ? (folderTypes ?? new[] { FolderType.Mixed }).Select(type => new RootFolder { FolderType = type }).ToList()
                    : throw new AssertionException(method.Name));
                var editions = legacy
                    ? Proxy<IEditionService>((method, args) =>
                    {
                        Assert.That(method.Name, Is.EqualTo(nameof(IEditionService.GetMonitoredEditionsForBookList)));
                        var bookIds = ((IReadOnlyCollection<int>)args[0]).ToHashSet();
                        return _database.Query<Edition>("SELECT * FROM \"Editions\" WHERE \"Monitored\" = true")
                            .Where(edition => bookIds.Contains(edition.BookId)).ToList();
                    })
                    : new EditionService(Editions, _events, _logger);
                var repository = new SeriesBookLinkRepository(_database, _events);
                var links = seriesReads == null ? repository : Proxy<ISeriesBookLinkRepository>((method, args) =>
                {
                    Assert.That(method.Name, Is.EqualTo(nameof(ISeriesBookLinkRepository.GetLinksByBook)));
                    var ids = (List<int>)args[0];
                    seriesReads.Add(ids.ToArray());
                    return repository.GetLinksByBook(ids);
                });
                var aliases = new ProviderAliasService(new ProviderAliasRepository(_database, _events));
                var fileRepository = new MediaFileRepository(_database, _events);
                var files = Proxy<IMediaFileService>((method, args) => method.Name == nameof(IMediaFileService.GetFilesByBooks)
                    ? fileRepository.GetFilesByBooks((List<int>)args[0])
                    : throw new AssertionException(method.Name));
                var bookRepository = legacy ? new LegacyListBookRepository(_database, _events, reverseScopedBooks) : _books;
                var books = new BookService(bookRepository, editions, _events, authors, files, roots, links, null, _logger, providerAliasService: aliases);
                var series = new SeriesBookLinkService(links);
                var stats = new AuthorStatisticsService(new AuthorStatisticsRepository(_database), new CacheManager());
                covers ??= Proxy<IMapCoversToLocal>((_, _) => null);
                return (
                    new BookController(authors, books, null, editions, null, series, stats,
                        null, covers, null, null, null, _events, roots,
                        new QualityProfileExistsValidator(new TestQualityProfileService()),
                        new MetadataProfileExistsValidator(new TestMetadataProfileService()), logger ?? _logger, providerAliasService: aliases),
                    new CalendarController(books, series, stats, covers, null, null), books);
            }
        }
    }
}
