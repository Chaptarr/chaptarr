using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Chaptarr.Core.Test.Common;
using Dapper;
using NLog;
using Newtonsoft.Json;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Commands;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Books.Services;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.ImportLists.Exclusions;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.MetadataSource;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Books
{
    public partial class PersistedAliasPendingLifecycleFixture
    {
        private const string ExactWork = "hc:7000";
        private const string ExactEdition = "hc:edition:3000";

        private static MonitoringConfig ExactRequest(bool strict, bool search)
        {
            var config = SearchConfig(BookMediaType.Audiobook, ExactWork, false, ExactEdition);
            var target = config.AudiobookNarrations.Single();
            target.RequireExactEdition = strict;
            target.SourceEditionId = ExactEdition;
            target.RequiresEdition = true;
            target.Search = search;
            target.MonitorBook = strict ? true : null;
            if (!search || strict) config.AudiobookBooksToSearch = null;
            if (strict) config.AudiobookBooksToMonitor = null;
            return config;
        }

        private static AuthorLibraryService ExactLibrary(Harness h, Action atFetch = null, IManageCommandQueue queue = null, IBookService books = null,
            bool omitCatalogEdition = false)
        {
            var logger = LogManager.GetCurrentClassLogger();
            var authors = new AuthorService(h.Authors, h.EventAggregator, null, null, h.Queue, new CacheManager(), h.Books, null,
                logger, null, null, new Lazy<IBookService>(() => h.BookService), h.Database, h.Aliases);
            var catalog = h.Authors.Get(h.Author.Id);
            catalog.Books = h.BookService.GetBooksByAuthor(h.Author.Id);
            if (omitCatalogEdition)
                foreach (var book in catalog.Books) book.Editions?.Clear();
            return new AuthorLibraryService(authors, Proxy<IProvideAuthorInfo>((_, _) =>
            {
                atFetch?.Invoke();
                return catalog;
            }), books ?? h.BookService, null, h.EditionService, null, null, null, Proxy<IBuildAuthorPaths>((_, _) => h.Author.Path),
                null, queue ?? h.Queue, h.EventAggregator,
                h.Pending, h.Database, Proxy<IImportListExclusionService>((_, _) => new List<ImportListExclusion>()), null, null, logger);
        }

        private static void ReplayExact(Harness h, Action atFetch = null, IManageCommandQueue queue = null, IBookService books = null,
            Action atWorkLookup = null, bool omitCatalogEdition = false)
        {
            var works = Proxy<IProvideBookInfo>((_, args) =>
            {
                atWorkLookup?.Invoke();
                return Tuple.Create(h.Author.HardcoverAuthorId,
                    h.BookService.GetBooksByAuthor(h.Author.Id).First(book => book.MediaType == (BookMediaType)args[1] &&
                        BookIdentity.GetStableWorkProviderIdentityTokens(book).Contains((string)args[0])), new List<Author> { h.Author });
            });
            new ProcessPendingImportsCommandHandler(h.Pending, ExactLibrary(h, atFetch, queue, books, omitCatalogEdition), h.BookService, works, h.Queue,
                h.EventAggregator, LogManager.GetCurrentClassLogger())
                .Execute(new ProcessPendingImportsCommand());
        }

        [Test]
        public void locked_exact_writer_rolls_back_a_changed_catalog_row([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var edition = h.BookService.GetBook(book.Id).Editions.Single();
                var request = ExactRequest(true, false).AudiobookNarrations.Single();
                Assert.Throws<ExactAudiobookEditionException>(() => h.BookService.PinExactAudiobook(h.Author, request, edition, true,
                    (connection, transaction) => connection.Execute("UPDATE \"Editions\" SET \"ReadingFormatId\" = 1 WHERE \"Id\" = @Id", new { edition.Id }, transaction)));
                var reloaded = h.BookService.GetBook(book.Id);
                Assert.That(reloaded.IsMonitored(), Is.False);
                Assert.That(reloaded.AnyEditionOk, Is.True);
                Assert.That(reloaded.Editions.Single().ManualAdd, Is.False);
                Assert.That(reloaded.Editions.Single().ReadingFormatId, Is.EqualTo(2));
            });
        }

        [Test]
        public void strict_replay_pins_and_searches_only_the_supplied_source([Values(false, true)] bool postgres,
            [Values(false, true)] bool exactPresent)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: "hc:edition:3001");
                if (exactPresent)
                {
                    h.EditionService.InsertMany(new() { new Edition { BookId = book.Id, Title = book.Title,
                        ForeignEditionId = ExactEdition + "-audiobook", TitleSlug = Guid.NewGuid().ToString("N"),
                        ReadingFormatId = 2, Narrator = "Fixture Narrator", Language = "eng" } });
                }
                var request = ExactRequest(true, true);
                request.AudiobookNarrations.Single().NarratorNames = new() { "Fixture Narrator" };
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, request, "UserInterface").Result;
                ReplayExact(h);
                var saved = h.BookService.GetBook(book.Id);
                Assert.That(saved.IsMonitored(), Is.EqualTo(exactPresent));
                Assert.That(BookEditionIdentity.HasExactAudiobookPin(saved, ExactWork, ExactEdition), Is.EqualTo(exactPresent));
                if (!exactPresent)
                {
                    Assert.That(saved.AnyEditionOk, Is.True);
                    Assert.That(h.Requests.Get(id).LastError, Does.Contain(ExactEdition));
                    Assert.That(h.Commands.OfType<BookSearchCommand>(), Is.Empty);
                    return;
                }
                Assert.That(h.Requests.Find(id), Is.Null);
                Assert.That(FetchQueued(h), Is.EqualTo(new[] { book.Id }));
                saved.AnyEditionOk = true;
                h.Books.Update(saved);
                Assert.That(FetchQueued(h), Is.Empty);
            });
        }

        [Test]
        public void work_only_search_does_not_grant_exact_permission([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, false), "UserInterface").Result;
                h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, SearchConfig(BookMediaType.Audiobook, ExactWork, false), "UserInterface").GetAwaiter().GetResult();
                var saved = h.Requests.Get(id);
                Assert.That(RequestedBookSearch.Read(saved.ExplicitBookSearches).Single().Matches(BookMediaType.Audiobook, ExactWork, null), Is.True);
                Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(saved.AudiobookNarrations).Single().Search, Is.False);
            });
        }

        [Test]
        public void failed_receipt_is_not_reused_across_edition_modes([Values(false, true)] bool postgres, [Values(false, true)] bool strictFirst)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                int Add(bool strict) => h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(strict, true), "UserInterface").Result;
                var prior = h.Requests.Get(Add(strictFirst));
                h.Pending.UpdateStatus(prior, PendingImportStatus.Failed, "Edition unavailable", prior.Version);
                Assert.That(Add(!strictFirst), Is.Not.EqualTo(prior.Id));
                Assert.That(h.Requests.Get(prior.Id).OverallStatus, Is.EqualTo(PendingImportStatus.Failed));
            });
        }

        [Test]
        public void strict_merge_preserves_the_side_of_an_author_setup([Values(false, true)] bool postgres,
            [Values(false, true)] bool audio, [Values(false, true)] bool strictFirst)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var settings = new MonitoringConfig { IsAuthorSettingsRequest = true, CreateAudiobook = audio, CreateEbook = !audio };
                var requests = new[] { ExactRequest(true, false), settings };
                // Queue setup for an author whose catalog is not in the library yet.
                var pending = new PendingAuthorImportService(h.Requests, Proxy<IAuthorService>((_, _) => null), h.EventAggregator, LogManager.GetCurrentClassLogger());
                foreach (var config in strictFirst ? requests : requests.Reverse())
                    pending.EnqueueAsync(h.Author.HardcoverAuthorId, config, "UserInterface").GetAwaiter().GetResult();
                var receipt = h.Requests.All().Single();
                Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(receipt.AudiobookNarrations).Single().HasSeparateAudiobookSetup, Is.EqualTo(audio));
            });
        }

        [Test]
        public void stale_legacy_writer_cannot_pin_or_search_after_promotion([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(false, true), "UserInterface").Result;
                h.Configure = _ => h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, false), "UserInterface").GetAwaiter().GetResult();
                h.Run();
                Assert.That(h.Books.Get(book.Id).AnyEditionOk, Is.True);
                Assert.That(h.Commands.OfType<BookSearchCommand>(), Is.Empty);
                var receipt = h.Requests.Get(id);
                Assert.That(receipt.IsActive(), Is.True);
                Assert.That(RequestedBookSearch.Read(receipt.ExplicitBookSearches).Single().RequireExactEdition, Is.True);
            });
        }

        [Test]
        public void changed_version_stops_exact_write_search_or_acknowledgement([Values(false, true)] bool postgres,
            [Values("fetch", "pin", "push")] string phase)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, true), "UserInterface").Result;
                void Merge() => h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, SearchConfig(BookMediaType.Ebook, "hc:9000", false), "UserInterface").GetAwaiter().GetResult();
                if (phase == "pin") h.EventPublished = message => { if (message is BookEditedEvent) Merge(); };
                var queue = Proxy<IManageCommandQueue>((method, args) =>
                {
                    var result = method.Invoke(h.Queue, args);
                    if (phase == "push") Merge();
                    return result;
                });
                ReplayExact(h, phase == "fetch" ? Merge : null, queue);
                var saved = h.Requests.Get(id);
                Assert.That(saved.IsActive(), Is.True);
                Assert.That(RequestedBookSearch.Read(saved.ExplicitBookSearches), Has.Count.EqualTo(2));
                Assert.That(JsonConvert.DeserializeObject<string[]>(saved.EbookBooksToMonitor), Does.Contain("hc:9000"));
                Assert.That(h.Commands.OfType<BookSearchCommand>().Count(), Is.EqualTo(phase == "push" ? 1 : 0));
                Assert.That(BookEditionIdentity.HasExactAudiobookPin(h.BookService.GetBook(book.Id), ExactWork, ExactEdition),
                    Is.EqualTo(phase != "fetch"));
            });
        }

        [Test]
        public void replay_after_pin_merge_does_not_override_manual_withdrawal([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, true), "UserInterface").Result;
                PendingAuthorImport atEdit = null;
                h.EventPublished = message =>
                {
                    if (message is not BookEditedEvent) return;
                    h.EventPublished = null;
                    atEdit = h.Requests.Get(id);
                    h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, SearchConfig(BookMediaType.Ebook, "hc:9000", false), "UserInterface").GetAwaiter().GetResult();
                };
                ReplayExact(h);
                var merged = h.Requests.Get(id);
                Assert.That(merged.IsActive(), Is.True);
                Assert.That(BookEditionIdentity.HasExactAudiobookPin(h.BookService.GetBook(book.Id), ExactWork, ExactEdition), Is.True);
                Assert.That(h.Commands.OfType<BookSearchCommand>(), Is.Empty);

                var changed = h.Books.Get(book.Id);
                changed.AnyEditionOk = true;
                h.Books.Update(changed);
                var ebook = h.AddBook(BookMediaType.Ebook, "hc:9000", "hc:edition:9002");
                h.Pending.RetryNow(id);
                ReplayExact(h);
                Assert.Multiple(() =>
                {
                    Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(atEdit.AudiobookNarrations).Single().PinnedBookId, Is.EqualTo(book.Id));
                    Assert.That(merged.Version, Is.EqualTo(atEdit.Version + 1));
                    Assert.That(merged.AudiobookNarrations, Is.EqualTo(atEdit.AudiobookNarrations));
                    Assert.That(RequestedBookSearch.Read(merged.ExplicitBookSearches), Has.Count.EqualTo(2));
                    Assert.That(JsonConvert.DeserializeObject<string[]>(merged.EbookBooksToMonitor), Does.Contain("hc:9000"));
                    Assert.That(h.Books.Get(book.Id).AnyEditionOk, Is.True, "Manual automatic selection was overwritten");
                    Assert.That(h.Commands.OfType<BookSearchCommand>().Any(command => command.ExactAudiobookEditionId != null),
                        Is.False, "Replay dispatched an exact search after withdrawal");
                    Assert.That(h.Books.Get(ebook.Id).IsMonitored(), Is.True);
                    Assert.That(h.Commands.OfType<BookSearchCommand>().SelectMany(command => command.BookIds), Is.EqualTo(new[] { ebook.Id }));
                    Assert.That(h.Requests.Get(id).OverallStatus, Is.EqualTo(PendingImportStatus.PartialSuccess));
                    Assert.That(h.Requests.Get(id).LastError, Does.Contain(ExactEdition));
                });
            });
        }

        [Test]
        public void pin_commits_before_edit_even_without_an_authorized_search([Values(false, true)] bool postgres,
            [Values(false, true)] bool searchRequested)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, searchRequested), "UserInterface").Result;
                var before = h.Requests.Get(id);
                if (searchRequested)
                {
                    before.ExplicitBookSearches = "[]";
                    Assert.That(h.Requests.TryUpdateRequest(before, before.Version), Is.True);
                }
                PendingAuthorImport atEdit = null;
                h.EventPublished = message => { if (message is BookEditedEvent) atEdit = h.Requests.Get(id); };
                ReplayExact(h);
                var target = JsonConvert.DeserializeObject<RequestedNarration[]>(atEdit.AudiobookNarrations).Single();
                Assert.That(atEdit.Version, Is.EqualTo(before.Version + 1));
                Assert.That(target.PinnedBookId, Is.EqualTo(book.Id));
                Assert.That(target.Search, Is.EqualTo(searchRequested));
                Assert.That(atEdit.ExplicitBookSearches, Is.EqualTo(before.ExplicitBookSearches));
                Assert.That(BookEditionIdentity.HasExactAudiobookPin(h.BookService.GetBook(book.Id), ExactWork, ExactEdition), Is.True);
                Assert.That(h.Requests.Find(id), Is.Null);
                Assert.That(h.Commands.OfType<BookSearchCommand>(), Is.Empty);
            });
        }

        [Test]
        public void exception_after_checkpoint_rolls_back_the_pin_and_retries_cleanly([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, true), "UserInterface").Result;
                var before = h.Requests.Get(id);
                PendingAuthorImport staged = null;
                var books = Proxy<IBookService>((method, args) =>
                {
                    if (method.Name == nameof(IBookService.PinExactAudiobook))
                    {
                        var checkpoint = (Action<IDbConnection, IDbTransaction, int>)args[5];
                        args[5] = new Action<IDbConnection, IDbTransaction, int>((connection, tx, bookId) =>
                        {
                            checkpoint(connection, tx, bookId);
                            staged = connection.QuerySingle<PendingAuthorImport>("SELECT * FROM \"PendingAuthorImport\" WHERE \"Id\" = @id", new { id }, tx);
                            throw new InvalidOperationException("Injected failure after the queued pin write");
                        });
                    }
                    return method.Invoke(h.BookService, args);
                });
                ReplayExact(h, books: books);
                Assert.That(staged, Is.Not.Null);
                Assert.That(staged.Version, Is.EqualTo(before.Version + 1));
                Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(staged.AudiobookNarrations).Single().PinnedBookId, Is.EqualTo(book.Id));
                var rolledBack = h.BookService.GetBook(book.Id);
                Assert.That(rolledBack.AnyEditionOk, Is.True);
                Assert.That(rolledBack.IsMonitored(), Is.False);
                Assert.That(rolledBack.Editions.Single().ManualAdd, Is.False);
                var retry = h.Requests.Get(id);
                Assert.That(retry.OverallStatus, Is.EqualTo(PendingImportStatus.Retrying));
                Assert.That(retry.Version, Is.EqualTo(before.Version + 1));
                Assert.That(retry.AudiobookNarrations, Is.EqualTo(before.AudiobookNarrations));
                Assert.That(retry.ExplicitBookSearches, Is.EqualTo(before.ExplicitBookSearches));
                Assert.That(h.Events.OfType<BookEditedEvent>(), Is.Empty);
                Assert.That(h.Commands.OfType<BookSearchCommand>(), Is.Empty);
                h.Pending.RetryNow(id);
                ReplayExact(h);
                Assert.That(h.Requests.Find(id), Is.Null);
                Assert.That(FetchQueued(h), Is.EqualTo(new[] { book.Id }));
            });
        }

        [Test]
        public void mismatched_checkpoint_rolls_back_the_verified_selection([Values(false, true)] bool postgres,
            [Values(false, true)] bool staleVersion)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: "hc:edition:3002");
                var original = h.BookService.GetBook(book.Id).Editions.Single();
                var edition = new Edition { Title = book.Title, TitleSlug = Guid.NewGuid().ToString("N"),
                    ForeignEditionId = ExactEdition, ReadingFormatId = 2 };
                var queued = ExactRequest(true, true);
                if (!staleVersion)
                {
                    var other = queued.AudiobookNarrations.Single();
                    other.SourceEditionId = other.EditionProviderId = "hc:edition:3001";
                }
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, queued, "UserInterface").Result;
                var before = JsonConvert.SerializeObject(h.Requests.Get(id));
                var snapshot = h.Requests.Get(id);
                if (staleVersion) snapshot.Version--;
                var request = ExactRequest(true, true).AudiobookNarrations.Single();
                var reached = false;
                Assert.Throws<OperationCanceledException>(() => h.BookService.PinExactAudiobook(h.Author, request, edition, true,
                    (_, _) => { }, (connection, tx, bookId) =>
                    {
                        reached = true;
                        PendingAuthorImportRepository.RecordExactPin(connection, tx, snapshot, request, bookId, h.Author.Id);
                    }));
                Assert.That(reached, Is.True);
                var saved = h.BookService.GetBook(book.Id);
                Assert.That(saved.AnyEditionOk, Is.True);
                Assert.That(saved.IsMonitored(), Is.False);
                Assert.That(saved.Editions.Single().Id, Is.EqualTo(original.Id));
                Assert.That(saved.Editions.Single().Monitored, Is.True);
                Assert.That(saved.Editions.Single().ManualAdd, Is.False);
                Assert.That(JsonConvert.SerializeObject(h.Requests.Get(id)), Is.EqualTo(before));
                Assert.That(h.Events.OfType<BookEditedEvent>(), Is.Empty);
            });
        }

        [Test]
        public void direct_search_rejection_retains_the_committed_pin([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var config = ExactRequest(true, true);
                h.RejectedBookId = book.Id;
                var queued = Assert.ThrowsAsync<PendingBookRequestException>(() => ExactLibrary(h).AddExactAudiobookAsync(
                    h.Author.HardcoverAuthorId, config, config.AudiobookNarrations.Single(), true, true));
                var receipt = h.Requests.Get(queued.PendingId);
                var target = JsonConvert.DeserializeObject<RequestedNarration[]>(receipt.AudiobookNarrations).Single();
                Assert.That(target.PinnedBookId, Is.EqualTo(book.Id));
                Assert.That(target.Search, Is.True);
                Assert.That(RequestedBookSearch.Read(receipt.ExplicitBookSearches).Single().Matches(BookMediaType.Audiobook, ExactWork, ExactEdition, true), Is.True);
                h.RejectedBookId = null;
                h.Events.Clear();
                ReplayExact(h);
                Assert.That(h.Events.OfType<BookEditedEvent>(), Is.Empty);
                Assert.That(FetchQueued(h), Is.EqualTo(new[] { book.Id }));
                Assert.That(h.Requests.Find(receipt.Id), Is.Null);
            });
        }

        [Test]
        public void committed_pin_resumes_when_metadata_is_unavailable_or_no_longer_lists_the_edition(
            [Values(false, true)] bool postgres, [Values(false, true)] bool unavailable)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                h.RejectedBookId = book.Id;
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, true), "UserInterface").Result;
                ReplayExact(h);
                var retry = h.Requests.Get(id);
                Assert.That(retry.OverallStatus, Is.EqualTo(PendingImportStatus.Retrying));
                Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(retry.AudiobookNarrations).Single().PinnedBookId, Is.EqualTo(book.Id));
                h.RejectedBookId = null;
                h.Events.Clear();
                h.Pending.RetryNow(id);

                Action unavailableMetadata = () => throw new InvalidOperationException("Metadata service unavailable");
                ReplayExact(h, atFetch: unavailable ? unavailableMetadata : null,
                    atWorkLookup: unavailable ? unavailableMetadata : null, omitCatalogEdition: !unavailable);

                Assert.That(h.Requests.Find(id), Is.Null);
                Assert.That(h.Events.OfType<BookEditedEvent>(), Is.Empty);
                Assert.That(FetchQueued(h), Is.EqualTo(new[] { book.Id }));
                Assert.That(BookEditionIdentity.HasExactAudiobookPin(h.BookService.GetBook(book.Id), ExactWork, ExactEdition), Is.True);
            });
        }

        [Test]
        public void committed_pin_retry_finishes_missing_audiobook_settings([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var author = h.Authors.Get(h.Author.Id);
                author.AudiobookQualityProfileId = null;
                author.AudiobookMetadataProfileId = null;
                author.AudiobookRootFolderPath = null;
                author.AudiobookMonitored = null;
                h.Authors.Update(author);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                var config = ExactRequest(true, true);
                config.CreateAudiobook = true;
                config.AudiobookQualityProfileId = 7;
                config.AudiobookMetadataProfileId = 8;
                config.AudiobookRootFolderPath = @"C:\RequestedAudio";
                config.AudiobookMonitored = true;
                var id = h.Pending.EnqueueAsync(author.HardcoverAuthorId, config, "UserInterface").Result;
                h.EventPublished = message =>
                {
                    if (message is not BookEditedEvent) return;
                    h.EventPublished = null;
                    h.Pending.RetryNow(id);
                };
                ReplayExact(h);
                var paused = h.Requests.Get(id);
                Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(paused.AudiobookNarrations).Single().PinnedBookId, Is.EqualTo(book.Id));
                Assert.That(h.Authors.Get(author.Id).HasMediaTypeSettings(BookMediaType.Audiobook), Is.False);
                Assert.That(FetchQueued(h), Is.Empty);
                h.Events.Clear();
                ReplayExact(h);
                var updated = h.Authors.Get(author.Id);
                Assert.Multiple(() =>
                {
                    Assert.That(updated.AudiobookQualityProfileId, Is.EqualTo(7));
                    Assert.That(updated.AudiobookMetadataProfileId, Is.EqualTo(8));
                    Assert.That(updated.AudiobookRootFolderPath, Is.EqualTo(config.AudiobookRootFolderPath));
                    Assert.That(updated.AudiobookMonitored, Is.True);
                    Assert.That(updated.EbookRootFolderPath, Is.EqualTo(author.EbookRootFolderPath));
                    Assert.That(updated.EbookMonitored, Is.EqualTo(author.EbookMonitored));
                    Assert.That(h.Events.OfType<BookEditedEvent>(), Is.Empty);
                    Assert.That(FetchQueued(h), Is.EqualTo(new[] { book.Id }));
                    Assert.That(h.Requests.Find(id), Is.Null);
                });
            });
        }

        [Test]
        public void rejected_search_cannot_repin_a_withdrawn_edition([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var book = h.AddBook(work: ExactWork, edition: ExactEdition);
                h.RejectedBookId = book.Id;
                var id = h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(true, true), "UserInterface").Result;
                ReplayExact(h);
                var retry = h.Requests.Get(id);
                Assert.That(retry.OverallStatus, Is.EqualTo(PendingImportStatus.Retrying));
                Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(retry.AudiobookNarrations).Single().PinnedBookId, Is.EqualTo(book.Id));
                var changed = h.Books.Get(book.Id);
                changed.AnyEditionOk = true;
                h.Books.Update(changed);
                h.RejectedBookId = null;
                h.Pending.RetryNow(id);
                ReplayExact(h);
                Assert.That(h.Requests.Get(id).OverallStatus, Is.EqualTo(PendingImportStatus.Failed));
                Assert.That(h.Requests.Get(id).LastError, Does.Contain(ExactEdition));
                Assert.That(h.Books.Get(book.Id).AnyEditionOk, Is.True);
                Assert.That(h.Commands.OfType<BookSearchCommand>(), Is.Empty);
            });
        }

        [Test]
        public void legacy_source_collision_refuses_only_the_new_exact_request([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                int Add(MonitoringConfig config) => h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, config, config.RequestedBy).GetAwaiter().GetResult();
                var first = ExactRequest(false, true);
                first.AudiobookNarrations[0].SourceEditionId = null;
                var id = Add(first);
                var before = JsonConvert.SerializeObject(h.Requests.Get(id));
                Assert.That(() => Add(ExactRequest(true, false)), Throws.TypeOf<ExactAudiobookEditionException>());
                Assert.That(JsonConvert.SerializeObject(h.Requests.Get(id)), Is.EqualTo(before));
                Assert.That(Add(SearchConfig(BookMediaType.Ebook, ExactWork, false)), Is.EqualTo(id));
                Assert.That(Add(SearchConfig(BookMediaType.Audiobook, "hc:8000", false)), Is.EqualTo(id));
                var saved = h.Requests.Get(id);
                Assert.That(RequestedBookSearch.Read(saved.ExplicitBookSearches), Has.Count.EqualTo(3));
                Assert.That(RequestedBookSearch.Read(saved.ExplicitBookSearches).Any(search => search.RequireExactEdition), Is.False);
            });
        }

        [Test]
        public void same_source_promotion_preserves_the_exact_search([Values(false, true)] bool postgres, [Values(false, true)] bool strictFirst)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                int Add(bool strict) => h.Pending.EnqueueAsync(h.Author.HardcoverAuthorId, ExactRequest(strict, !strict), "Seerr").Result;
                var id = Add(strictFirst);
                var old = h.Requests.Get(id);
                var previous = h.Requests.Get(id);
                Assert.That(Add(!strictFirst), Is.EqualTo(id));
                var promoted = h.Requests.Get(id);
                Assert.That(promoted.Version, Is.GreaterThan(old.Version));
                var permission = RequestedBookSearch.Read(promoted.ExplicitBookSearches).Single();
                Assert.That(permission.Matches(BookMediaType.Audiobook, ExactWork, ExactEdition, true), Is.True);
                Assert.That(JsonConvert.DeserializeObject<RequestedNarration[]>(promoted.AudiobookNarrations).Single().RequireExactEdition, Is.True);
                old.ExplicitBookSearches = old.AudiobookNarrations = old.AudiobookBooksToAdd = old.AudiobookBooksToMonitor = old.AudiobookBooksToSearch = "[]";
                Assert.That(h.Pending.SaveProgress(old, previous), Is.False);
                Assert.That(h.Pending.TryDeleteIfUnchanged(old), Is.False);
                var saved = h.Requests.Get(id);
                Assert.That(JsonConvert.SerializeObject(saved), Is.EqualTo(JsonConvert.SerializeObject(promoted)));
            });
        }

        [TestCase("hc-ed:2689011", "hc:edition:2689011")]
        [TestCase("HC:edition:2689011-audiobook", "hc:edition:2689011")]
        [TestCase("hc:2689011", null)]
        [TestCase("2689011", null)]
        [TestCase("hc:edition:2689011-ebook", null)]
        [TestCase("ol:OL123W", null)]
        [TestCase("az:b007978nu6-audiobook", "az:B007978NU6")]
        [TestCase("gb:AbCd", "gb:AbCd")]
        public void exact_audiobook_uses_the_source_namespace(string id, string expected)
        {
            Assert.That(BookEditionIdentity.AudiobookSourceEditionId(id), Is.EqualTo(expected));
        }
    }
}
