using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using Chaptarr.Core.Test.Common;
using Chaptarr.Core.Test.MetadataSource.BookInfo;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Common.Messaging;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Commands;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Books.Services;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.ImportLists.Exclusions;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MetadataSource;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Books
{
    [TestFixture]
    public class PendingAuthorImportRetryFixture
    {
        private class RepositoryProxy : DispatchProxy
        {
            public PendingAuthorImport Active { get; set; }
            public PendingAuthorImport Inserted { get; private set; }
            public PendingAuthorImport Updated { get; private set; }
            public Func<PendingAuthorImport, long, bool> TryUpdate { get; set; }
            public int UnfencedUpdateCount { get; private set; }
            public int FencedUpdateCount { get; private set; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                switch (targetMethod?.Name)
                {
                    case nameof(IPendingAuthorImportRepository.Find):
                        return Active?.Id == (int)args[0] ? Active : null;
                    case nameof(IPendingAuthorImportRepository.GetActiveByProviderId):
                        return Active?.IsActive() == true &&
                               string.Equals(Active.ProviderId, (string)args[0], StringComparison.OrdinalIgnoreCase)
                            ? Active
                            : null;
                    case "GetFailedByProviderId":
                        return Active?.OverallStatus == PendingImportStatus.Failed &&
                               string.Equals(Active.ProviderId, (string)args[0], StringComparison.OrdinalIgnoreCase)
                            ? new List<PendingAuthorImport> { Active }
                            : new List<PendingAuthorImport>();
                    case nameof(IPendingAuthorImportRepository.Insert):
                        Inserted = (PendingAuthorImport)args[0];
                        Inserted.Id = 123;
                        return Inserted;
                    case nameof(IPendingAuthorImportRepository.Update):
                        UnfencedUpdateCount++;
                        Updated = (PendingAuthorImport)args[0];
                        Active = Updated;
                        return Updated;
                    case nameof(IPendingAuthorImportRepository.TryUpdateRequest):
                        FencedUpdateCount++;
                        var candidate = (PendingAuthorImport)args[0];
                        var expectedVersion = (long)args[1];
                        candidate.Version = expectedVersion + 1;
                        if (TryUpdate != null && !TryUpdate(candidate, expectedVersion))
                        {
                            return false;
                        }

                        Updated = candidate;
                        Active = candidate;
                        return true;
                    case nameof(IPendingAuthorImportRepository.TryDelete):
                        var id = (int)args[0];
                        var deleteVersion = (long)args[1];
                        if (Active?.Id != id || Active.Version != deleteVersion)
                        {
                            return false;
                        }

                        Active = null;
                        return true;
                    default:
                        throw new NotImplementedException($"Repository method {targetMethod?.Name} is not implemented by this test proxy");
                }
            }
        }

        private class AuthorServiceProxy : DispatchProxy
        {
            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod?.Name == nameof(IAuthorService.FindByProviderId))
                {
                    return null;
                }

                throw new NotImplementedException($"Author service method {targetMethod?.Name} is not implemented by this test proxy");
            }
        }

        private sealed class RecordingEventAggregator : IEventAggregator
        {
            public List<IEvent> Events { get; } = new();

            public void PublishEvent<TEvent>(TEvent @event)
                where TEvent : class, IEvent
            {
                Events.Add(@event);
            }
        }

        [TestCase(false, 0)]
        [TestCase(true, 0)]
        [TestCase(false, 1)]
        [TestCase(true, 1)]
        [TestCase(false, 2)]
        [TestCase(true, 2)]
        [NonParallelizable]
        public void metadata_202_hint_should_preserve_the_existing_later_attempt_schedule(bool postgres, int source)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = new RecordingEventAggregator();
                var authors = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
                var repository = new PendingAuthorImportRepository(database, events);
                var pending = new PendingAuthorImportService(repository, authors, events, LogManager.GetCurrentClassLogger());
                repository.Insert(new PendingAuthorImport
                {
                    ProviderId = "hc:9001", ProviderPrefix = "hc", RequestedBy = "ImportList:Shelf", Version = 1,
                    OverallStatus = PendingImportStatus.Pending, AudiobookStatus = PendingImportStatus.Pending,
                    EbookStatus = PendingImportStatus.NotRequested, AttemptCount = 3, CreatedAt = DateTime.UtcNow,
                    NextAttemptAt = DateTime.UtcNow.AddMinutes(-1),
                    AudiobookBooksToMonitor = source == 2 ? "[\"hc:1001\"]" : null
                });
                var httpCalls = 0;
                var metadata = BookInfoProxyCanonicalLookupFixture.CreateProxy(Proxy<IHttpClient>((method, args) =>
                {
                    httpCalls++;
                    var headers = new HttpHeader { ContentType = "application/json" };
                    headers.Add("Retry-After", "60");
                    var response = new HttpResponse((HttpRequest)args[0], headers, "null", HttpStatusCode.Accepted);
                    return method.Name.EndsWith("Async", StringComparison.Ordinal) ? Task.FromResult(response) : response;
                }));
                var queue = Proxy<IManageCommandQueue>((method, args) => new CommandModel());
                IProvideAuthorInfo authorInfo = source == 1 ? metadata : Proxy<IProvideAuthorInfo>((method, args) =>
                    metadata.GetAuthorInfo((string)args[0], (bool)args[1]));
                IAuthorLibraryService library = source == 2
                    ? Proxy<IAuthorLibraryService>((method, args) => Task.FromResult(new Author { Id = 42 }))
                    : new AuthorLibraryService(authors, authorInfo, null, null, null, null, null,
                        new TestQualityProfileService(), null, null, queue, events, pending, database,
                        Proxy<IImportListExclusionService>((method, args) => new List<ImportListExclusion>()),
                        null, null, LogManager.GetCurrentClassLogger());
                var before = DateTime.UtcNow;
                new ProcessPendingImportsCommandHandler(pending, library,
                    Proxy<IBookService>((method, args) => new List<Book>()), metadata, new NzbDrone.Core.MediaCover.DeferredCoverService(NLog.LogManager.GetCurrentClassLogger(), null),  queue, events,
                    LogManager.GetCurrentClassLogger()).Execute(new ProcessPendingImportsCommand());
                var reloaded = new PendingAuthorImportService(new PendingAuthorImportRepository(database, events),
                    authors, events, LogManager.GetCurrentClassLogger());
                var saved = reloaded.GetByProviderId("hc:9001");
                Assert.That(saved.NextAttemptAt, Is.InRange(before.AddMinutes(23.9), DateTime.UtcNow.AddMinutes(36.1)));
                Assert.That(saved.AttemptCount, Is.EqualTo(4));
                Assert.That(saved.OverallStatus, Is.EqualTo(PendingImportStatus.Retrying));
                Assert.That(reloaded.GetDueForProcessing(), Is.Empty);
                Assert.That(httpCalls, Is.EqualTo(1));
            });
        }

        [Test]
        public void schedule_retry_should_not_turn_a_transient_wait_into_failure_at_the_legacy_ceiling()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var events = new RecordingEventAggregator();
            var subject = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(), events, LogManager.GetCurrentClassLogger());
            var item = new PendingAuthorImport
            {
                Id = 42,
                ProviderId = "gr:42",
                AttemptCount = 99,
                MaxAttempts = 100,
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Retrying
            };
            repositoryProxy.Active = item;
            var before = DateTime.UtcNow;

            subject.ScheduleRetry(item, PendingAuthorImportRetryReason.AuthorNotYetAvailable);

            Assert.That(item.AttemptCount, Is.EqualTo(100));
            Assert.That(item.MaxAttempts, Is.Zero);
            Assert.That(item.OverallStatus, Is.EqualTo(PendingImportStatus.Retrying));
            Assert.That(item.AudiobookStatus, Is.EqualTo(PendingImportStatus.Pending));
            Assert.That(item.EbookStatus, Is.EqualTo(PendingImportStatus.NotRequested));

            // A long-running wait stays Retrying forever, but at the capped backoff rather than every five minutes.
            Assert.That(item.NextAttemptAt, Is.InRange(before.AddHours(4.79), DateTime.UtcNow.AddHours(7.21)));
            Assert.That(repositoryProxy.Updated, Is.SameAs(item));
            Assert.That(events.Events, Has.None.InstanceOf<PendingAuthorImportFailedEvent>());
        }

        [Test]
        public void schedule_retry_should_not_push_back_a_request_merged_in_after_the_worker_read_it()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var subject = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(), new RecordingEventAggregator(), LogManager.GetCurrentClassLogger());

            // The worker processed version 5 at attempt 99; meanwhile a new request was merged
            // in (version 6) and made due straight away.
            var dueNow = DateTime.UtcNow;
            var processed = new PendingAuthorImport
            {
                Id = 42, ProviderId = "gr:42", AttemptCount = 99, Version = 5, NextAttemptAt = dueNow.AddHours(-6),
                AudiobookStatus = PendingImportStatus.Pending, EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Retrying
            };
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 42, ProviderId = "gr:42", AttemptCount = 99, Version = 6, NextAttemptAt = dueNow,
                AudiobookStatus = PendingImportStatus.Pending, EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending
            };

            subject.ScheduleRetry(processed, PendingAuthorImportRetryReason.AuthorNotYetAvailable);

            Assert.That(repositoryProxy.FencedUpdateCount, Is.Zero);
            Assert.That(repositoryProxy.Active.NextAttemptAt, Is.EqualTo(dueNow));
            Assert.That(repositoryProxy.Active.AttemptCount, Is.EqualTo(99));
            Assert.That(repositoryProxy.Active.LastError, Is.Null);
            Assert.That(processed.Version, Is.EqualTo(6));
        }

        [Test]
        public void schedule_retry_should_back_off_the_request_the_worker_processed()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var subject = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(), new RecordingEventAggregator(), LogManager.GetCurrentClassLogger());
            var item = new PendingAuthorImport
            {
                Id = 42, ProviderId = "gr:42", AttemptCount = 99, Version = 5, NextAttemptAt = DateTime.UtcNow,
                AudiobookStatus = PendingImportStatus.Pending, EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Retrying
            };
            repositoryProxy.Active = item;
            var before = DateTime.UtcNow;

            subject.ScheduleRetry(item, PendingAuthorImportRetryReason.AuthorNotYetAvailable);

            Assert.That(repositoryProxy.Updated.NextAttemptAt, Is.GreaterThan(before.AddHours(4.79)));
        }

        [TestCase(1, 60)]
        [TestCase(2, 300)]
        [TestCase(3, 900)]
        [TestCase(4, 1800)]
        [TestCase(5, 3600)]
        [TestCase(6, 10800)]
        [TestCase(7, 21600)]
        [TestCase(8, 21600)]
        [TestCase(8727, 21600)]
        [TestCase(int.MaxValue, 21600)]
        public void pending_import_retry_should_keep_the_first_hour_fast_then_back_off_to_a_ceiling(int attemptCount, double expectedSeconds)
        {
            var before = DateTime.UtcNow;
            var next = AuthorRetrySchedule.NextPendingImportAttempt(attemptCount);
            Assert.That(next, Is.InRange(before.AddSeconds(expectedSeconds * 0.8), DateTime.UtcNow.AddSeconds(expectedSeconds * 1.2)));
        }

        [Test]
        [NonParallelizable]
        public void pending_import_attempts_persist_the_ladder([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = new RecordingEventAggregator();
                var repository = new PendingAuthorImportRepository(database, events);
                var pending = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                    events, LogManager.GetCurrentClassLogger());
                var id = pending.EnqueueAsync("hc:9001", new MonitoringConfig
                {
                    AuthorName = "Queued author", CreateAudiobook = true, AudiobookBooksToAdd = new List<string> { "hc:1001" }
                }, "UserInterface").GetAwaiter().GetResult();
                var ladder = new[] { 60, 300, 900, 1800, 3600, 10800, 21600, 21600 };

                for (var attempt = 1; attempt <= ladder.Length; attempt++)
                {
                    var before = DateTime.UtcNow;
                    pending.ScheduleRetry(repository.Find(id), "Still waiting");
                    var saved = repository.Find(id);
                    Assert.That(saved.AttemptCount, Is.EqualTo(attempt));
                    Assert.That(saved.NextAttemptAt, Is.InRange(before.AddSeconds(ladder[attempt - 1] * 0.8 - 1),
                        DateTime.UtcNow.AddSeconds(ladder[attempt - 1] * 1.2 + 1)), $"attempt {attempt}");
                }
            });
        }

        [Test]
        [NonParallelizable]
        public void an_identical_list_resync_preserves_pending_backoff(
            [Values(false, true)] bool postgres, [Values(BookMediaType.Audiobook, BookMediaType.Ebook)] BookMediaType mediaType,
            [Values("gr:5001", null)] string editionProviderId)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = new RecordingEventAggregator();
                var repository = new PendingAuthorImportRepository(database, events);
                var pending = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                    events, LogManager.GetCurrentClassLogger());
                var ebook = mediaType == BookMediaType.Ebook;

                // A requested edition with no narrator names, exactly as list sync builds it on every run.
                // Add Book can also send one with no edition ID (a manual edition without provider IDs).
                MonitoringConfig Request() => new()
                {
                    AuthorName = "List author", QueueIfUnavailable = true, RequestedBy = "ImportList:Shelf",
                    CreateAudiobook = !ebook, CreateEbook = ebook,
                    AudiobookBooksToMonitor = ebook ? null : new List<string> { "hc:1001" },
                    EbookBooksToMonitor = ebook ? new List<string> { "hc:1001" } : null,
                    AudiobookNarrations = new List<RequestedNarration>
                    {
                        new() { MediaType = mediaType, WorkProviderId = "hc:1001", EditionProviderId = editionProviderId, RequiresEdition = true, Search = true }
                    }
                };

                var id = pending.EnqueueAsync("hc:9001", Request(), "ImportList:Shelf").GetAwaiter().GetResult();
                var waiting = repository.Find(id);
                waiting.AttemptCount = 5;
                waiting.NextAttemptAt = DateTime.UtcNow.AddHours(1);
                waiting.OverallStatus = PendingImportStatus.Retrying;
                Assert.That(repository.TryUpdateRequest(waiting, waiting.Version), Is.True);
                var before = repository.Find(id);

                for (var sync = 1; sync <= 3; sync++)
                {
                    Assert.That(pending.EnqueueAsync("hc:9001", Request(), "ImportList:Shelf").GetAwaiter().GetResult(), Is.EqualTo(id));
                    var after = repository.Find(id);
                    Assert.That(after.AttemptCount, Is.EqualTo(5), $"sync {sync}");
                    Assert.That(after.NextAttemptAt, Is.EqualTo(before.NextAttemptAt), $"sync {sync}");
                    Assert.That(after.Version, Is.EqualTo(before.Version), $"sync {sync}");
                }
            });
        }

        [Test]
        [NonParallelizable]
        public void list_demand_that_differs_only_in_the_authors_own_choices_preserves_pending_backoff([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = new RecordingEventAggregator();
                var repository = new PendingAuthorImportRepository(database, events);
                var pending = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                    events, LogManager.GetCurrentClassLogger());

                // Added by hand with nothing monitored while the author's metadata was not ready.
                var id = pending.EnqueueAsync("hc:9001", new MonitoringConfig
                {
                    AuthorName = "Hand-added author", QueueIfUnavailable = true, IsAuthorSettingsRequest = true,
                    CreateAudiobook = true, AudiobookMonitored = false,
                    AudiobookMonitorExistingMode = MonitorTypes.None, AudiobookMonitorNewItems = NewItemMonitorTypes.None
                }, MonitoringConfig.NativeAuthorAddOrigin).GetAwaiter().GetResult();

                // A list that monitors one of the author's books, sent the same way on every sync.
                MonitoringConfig ListRequest() => new()
                {
                    AuthorName = "Hand-added author", QueueIfUnavailable = true, RequestedBy = "ImportList:Shelf",
                    CreateAudiobook = true, AudiobookMonitored = true,
                    AudiobookMonitorExistingMode = MonitorTypes.SpecificBook, AudiobookMonitorNewItems = NewItemMonitorTypes.All,
                    AudiobookBooksToMonitor = new List<string> { "hc:1001" }
                };

                // The first sync brings new demand: the listed book.
                pending.EnqueueAsync("hc:9001", ListRequest(), "ImportList:Shelf").GetAwaiter().GetResult();
                var waiting = repository.Find(id);
                waiting.AttemptCount = 5;
                waiting.NextAttemptAt = DateTime.UtcNow.AddHours(1);
                waiting.OverallStatus = PendingImportStatus.Retrying;
                Assert.That(repository.TryUpdateRequest(waiting, waiting.Version), Is.True);
                var before = repository.Find(id);

                for (var sync = 1; sync <= 3; sync++)
                {
                    Assert.That(pending.EnqueueAsync("hc:9001", ListRequest(), "ImportList:Shelf").GetAwaiter().GetResult(), Is.EqualTo(id));
                    var after = repository.Find(id);
                    Assert.That(after.AttemptCount, Is.EqualTo(5), $"sync {sync}");
                    Assert.That(after.NextAttemptAt, Is.EqualTo(before.NextAttemptAt), $"sync {sync}");
                    Assert.That(after.Version, Is.EqualTo(before.Version), $"sync {sync}");
                    Assert.That(after.AudiobookMonitored, Is.False, $"sync {sync}");
                    Assert.That(after.AudiobookMonitorExistingMode, Is.EqualTo(MonitorTypes.None), $"sync {sync}");
                    Assert.That(after.AudiobookMonitorNewItems, Is.EqualTo(NewItemMonitorTypes.None), $"sync {sync}");
                }
            });
        }

        [Test]
        [NonParallelizable]
        public void pending_import_checks_keep_the_schedule_owned_by_the_latest_request(
            [Values(false, true)] bool postgres, [Values("book", "name", "tab", "retry", "narration")] string change)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var events = new RecordingEventAggregator();
                var repository = new PendingAuthorImportRepository(database, events);
                var pending = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                    events, LogManager.GetCurrentClassLogger());
                MonitoringConfig Request(string name, string work, string tab = "audiobook") => new()
                {
                    AuthorName = name, LastSelectedMediaType = tab, CreateAudiobook = true, AudiobookBooksToAdd = new List<string> { work },
                    AudiobookNarrations = change == "narration" ? new List<RequestedNarration>
                    {
                        new() { WorkProviderId = work, EditionProviderId = "gr:5001", RequiresEdition = true, Search = true }
                    } : null
                };
                var id = pending.EnqueueAsync("hc:9001", Request("Original name", "hc:1001"), "UserInterface").GetAwaiter().GetResult();
                var queued = repository.Find(id);
                queued.AttemptCount = 99;
                queued.NextAttemptAt = DateTime.UtcNow.AddHours(1);
                queued.OverallStatus = PendingImportStatus.Retrying;
                Assert.That(repository.TryUpdateRequest(queued, queued.Version), Is.True);

                // The worker read this row, then the change below lands before its result is saved.
                var earlierCheck = repository.Find(id);
                if (change == "retry")
                {
                    pending.RetryNow(id);
                }
                else
                {
                    pending.EnqueueAsync("hc:9001", change == "tab"
                        ? Request("Original name", "hc:1001", "ebook")
                        : Request("Display name", change == "book" ? "hc:1002" : "hc:1001"), "UserInterface").GetAwaiter().GetResult();
                }

                var saved = repository.Find(id);
                var before = DateTime.UtcNow;
                Assert.That(saved.AttemptCount, Is.EqualTo(99));
                if (change is "name" or "tab" or "narration")
                {
                    // A display change is not new demand: the schedule stays and the result counts.
                    Assert.That(saved.Version, Is.Not.EqualTo(earlierCheck.Version));
                    Assert.That(saved.LastSelectedMediaType, Is.EqualTo(change == "tab" ? "ebook" : "audiobook"));
                    Assert.That(saved.NextAttemptAt, Is.EqualTo(earlierCheck.NextAttemptAt));
                    pending.ScheduleRetry(earlierCheck, "Still waiting");
                    Assert.That(repository.Find(id).NextAttemptAt, Is.InRange(before.AddHours(4.79), DateTime.UtcNow.AddHours(7.21)));
                    Assert.That(repository.Find(id).AttemptCount, Is.EqualTo(100));
                    return;
                }

                Assert.That(pending.GetDueForProcessing().ConvertAll(row => row.Id), Is.EqualTo(new[] { id }));

                pending.ScheduleRetry(earlierCheck, "Result from previous attempt");
                var afterStaleResult = repository.Find(id);
                Assert.That(afterStaleResult.Version, Is.EqualTo(saved.Version));
                Assert.That(afterStaleResult.NextAttemptAt, Is.EqualTo(saved.NextAttemptAt));
                Assert.That(afterStaleResult.AttemptCount, Is.EqualTo(saved.AttemptCount));
                Assert.That(afterStaleResult.LastError, Is.EqualTo(saved.LastError));

                pending.ScheduleRetry(afterStaleResult, "Still waiting");
                var checkedRequest = repository.Find(id);
                Assert.That(checkedRequest.AttemptCount, Is.EqualTo(100));
                Assert.That(checkedRequest.NextAttemptAt, Is.InRange(before.AddHours(4.79), DateTime.UtcNow.AddHours(7.21)));
            });
        }

        [Test]
        public void shared_author_retry_schedule_should_keep_its_five_minute_ceiling()
        {
            // Metadata sync and format sync share NextAttempt; only pending imports back off further.
            var before = DateTime.UtcNow;

            var next = AuthorRetrySchedule.NextAttempt(500);

            Assert.That(next, Is.InRange(before.AddSeconds(239), DateTime.UtcNow.AddSeconds(361)));
        }

        [Test]
        public void expected_version_status_update_should_leave_a_newer_merged_request_unchanged()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AuthorName = "Frank Herbert",
                RequestedBy = "UserInterface",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                LastError = "current merged request",
                Version = 6
            };
            var staleItem = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                Version = 5
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            var updated = subject.UpdateStatus(staleItem, PendingImportStatus.Failed, "excluded", expectedVersion: 5);

            Assert.That(updated, Is.False);
            Assert.That(repositoryProxy.Active.AudiobookStatus, Is.EqualTo(PendingImportStatus.Pending));
            Assert.That(repositoryProxy.Active.OverallStatus, Is.EqualTo(PendingImportStatus.Pending));
            Assert.That(repositoryProxy.Active.LastError, Is.EqualTo("current merged request"));
            Assert.That(repositoryProxy.Active.Version, Is.EqualTo(6));
            Assert.That(repositoryProxy.FencedUpdateCount, Is.Zero);
            Assert.That(staleItem.OverallStatus, Is.EqualTo(PendingImportStatus.Pending));
        }

        [Test]
        public void expected_version_status_update_should_fail_if_the_same_provider_request_was_replaced()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 59,
                ProviderId = "gr:58",
                AuthorName = "Frank Herbert",
                RequestedBy = "UserInterface",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                LastError = "replacement request",
                Version = 5
            };
            var staleItem = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                Version = 5
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            var updated = subject.UpdateStatus(staleItem, PendingImportStatus.Failed, "excluded", expectedVersion: 5);

            Assert.That(updated, Is.False);
            Assert.That(repositoryProxy.Active.Id, Is.EqualTo(59));
            Assert.That(repositoryProxy.Active.AudiobookStatus, Is.EqualTo(PendingImportStatus.Pending));
            Assert.That(repositoryProxy.Active.LastError, Is.EqualTo("replacement request"));
            Assert.That(repositoryProxy.Active.Version, Is.EqualTo(5));
            Assert.That(repositoryProxy.FencedUpdateCount, Is.Zero);
        }

        [TestCase(PendingImportStatus.Failed, PendingImportStatus.NotRequested, PendingImportStatus.Failed)]
        [TestCase(PendingImportStatus.NotRequested, PendingImportStatus.Failed, PendingImportStatus.Failed)]
        [TestCase(PendingImportStatus.Failed, PendingImportStatus.Failed, PendingImportStatus.Failed)]
        [TestCase(PendingImportStatus.Succeeded, PendingImportStatus.NotRequested, PendingImportStatus.Succeeded)]
        [TestCase(PendingImportStatus.NotRequested, PendingImportStatus.Succeeded, PendingImportStatus.Succeeded)]
        [TestCase(PendingImportStatus.Succeeded, PendingImportStatus.Failed, PendingImportStatus.PartialSuccess)]
        [TestCase(PendingImportStatus.Failed, PendingImportStatus.Succeeded, PendingImportStatus.PartialSuccess)]
        public void overall_status_only_counts_a_requested_format_as_successful(
            PendingImportStatus audio, PendingImportStatus ebook, PendingImportStatus expected)
        {
            var item = new PendingAuthorImport { AudiobookStatus = audio, EbookStatus = ebook };
            item.UpdateOverallStatus();
            Assert.That(item.OverallStatus, Is.EqualTo(expected));
            Assert.That(item.IsActive(), Is.False);
            if (expected == PendingImportStatus.Failed) Assert.That(item.IsComplete(), Is.True);
        }

        [Test]
        public void expected_version_failure_does_not_retry_against_a_request_merged_during_the_write()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var proxy = (RepositoryProxy)repository;
            var item = new PendingAuthorImport
            {
                Id = 58, ProviderId = "gr:58", AuthorName = "Frank Herbert", RequestedBy = "ImportList:Favorites",
                AudiobookStatus = PendingImportStatus.Pending, EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending, Version = 5
            };
            proxy.Active = new PendingAuthorImport
            {
                Id = item.Id, ProviderId = item.ProviderId, RequestedBy = item.RequestedBy,
                AudiobookStatus = item.AudiobookStatus, EbookStatus = item.EbookStatus,
                OverallStatus = item.OverallStatus, Version = item.Version
            };
            proxy.TryUpdate = (_, _) =>
            {
                proxy.Active = new PendingAuthorImport
                {
                    Id = item.Id, ProviderId = item.ProviderId, RequestedBy = "UserInterface",
                    AudiobookStatus = PendingImportStatus.Pending, EbookStatus = PendingImportStatus.NotRequested,
                    OverallStatus = PendingImportStatus.Pending, Version = 6
                };
                return false;
            };
            var subject = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(), new RecordingEventAggregator(), LogManager.GetCurrentClassLogger());

            Assert.That(subject.UpdateStatus(item, PendingImportStatus.Failed, "excluded", item.Version), Is.False);
            Assert.That(proxy.FencedUpdateCount, Is.EqualTo(1));
            Assert.That(proxy.Active.RequestedBy, Is.EqualTo("UserInterface"));
            Assert.That(proxy.Active.OverallStatus, Is.EqualTo(PendingImportStatus.Pending));
            Assert.That(item.OverallStatus, Is.EqualTo(PendingImportStatus.Pending));
        }

        [Test]
        public void expected_version_status_update_should_update_the_matching_request()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                Version = 5
            };
            var item = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                Version = 5
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            var updated = subject.UpdateStatus(item, PendingImportStatus.Failed, "author excluded", expectedVersion: 5);

            Assert.That(updated, Is.True);
            Assert.That(repositoryProxy.Active.AudiobookStatus, Is.EqualTo(PendingImportStatus.Failed));
            Assert.That(repositoryProxy.Active.OverallStatus, Is.EqualTo(PendingImportStatus.Failed));
            Assert.That(repositoryProxy.Active.LastError, Is.EqualTo("author excluded"));
            Assert.That(repositoryProxy.Active.Version, Is.EqualTo(6));
            Assert.That(item.OverallStatus, Is.EqualTo(PendingImportStatus.Failed));
            Assert.That(item.Version, Is.EqualTo(6));
            Assert.That(repositoryProxy.FencedUpdateCount, Is.EqualTo(1));
        }

        [Test]
        public async Task queued_narrations_survive_reload_merge_and_repeat_without_losing_either_pick()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var recorder = (RepositoryProxy)repository;
            var subject = new PendingAuthorImportService(repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(), new RecordingEventAggregator(), LogManager.GetCurrentClassLogger());
            var first = new MonitoringConfig
            {
                CreateAudiobook = true, CreateEbook = false,
                AudiobookNarrations = new List<RequestedNarration> { new() { WorkProviderId = "hc:100", EditionProviderId = "hc:201", NarratorNames = new List<string> { "Jim Dale" } } }
            };
            await subject.EnqueueAsync("gr:123", first, "test");
            recorder.Active = Newtonsoft.Json.JsonConvert.DeserializeObject<PendingAuthorImport>(Newtonsoft.Json.JsonConvert.SerializeObject(recorder.Inserted));
            var second = new MonitoringConfig
            {
                CreateAudiobook = true, CreateEbook = false,
                AudiobookNarrations = new List<RequestedNarration>
                {
                    new() { WorkProviderId = "HC:100", EditionProviderId = "HC:201", Search = true },
                    new() { WorkProviderId = "hc:100", EditionProviderId = "hc:202", NarratorNames = new List<string> { "Stephen Fry", "Jane Smith" }, Search = true }
                }
            };
            await subject.EnqueueAsync("gr:123", second, "test");
            var version = recorder.Active.Version;
            await subject.EnqueueAsync("gr:123", second, "test");
            var saved = Newtonsoft.Json.JsonConvert.DeserializeObject<List<RequestedNarration>>(recorder.Active.AudiobookNarrations);
            Assert.That(saved, Has.Count.EqualTo(2));
            Assert.That(saved.ConvertAll(request => request.EditionProviderId), Is.EquivalentTo(new[] { "hc:201", "hc:202" }));
            Assert.That(saved.TrueForAll(request => request.Search), Is.True);
            Assert.That(saved.Find(request => request.EditionProviderId == "hc:201").NarratorNames, Is.EqualTo(new[] { "Jim Dale" }));
            Assert.That(saved.Find(request => request.EditionProviderId == "hc:202").NarratorNames, Is.EqualTo(new[] { "Stephen Fry", "Jane Smith" }));
            Assert.That(recorder.Active.Version, Is.EqualTo(version));
            Assert.That(recorder.UnfencedUpdateCount, Is.Zero);
        }

        [Test]
        public async Task new_pending_import_should_persist_zero_as_the_unbounded_retry_marker()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            var subject = new PendingAuthorImportService(
                repository,
                authorService,
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            var id = await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig { CreateAudiobook = true },
                "test");

            Assert.That(id, Is.EqualTo(123));
            Assert.That(repositoryProxy.Inserted.MaxAttempts, Is.Zero);
            Assert.That(repositoryProxy.Inserted.OverallStatus, Is.EqualTo(PendingImportStatus.Retrying));
        }

        [Test]
        public async Task pending_import_should_persist_and_update_the_last_requested_media_type()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            var subject = new PendingAuthorImportService(
                repository,
                authorService,
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    LastSelectedMediaType = "audiobook"
                },
                "test");

            Assert.That(repositoryProxy.Inserted.LastSelectedMediaType, Is.EqualTo("audiobook"));

            repositoryProxy.Active = repositoryProxy.Inserted;
            await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateEbook = true,
                    LastSelectedMediaType = "ebook"
                },
                "test");

            Assert.That(repositoryProxy.Updated.LastSelectedMediaType, Is.EqualTo("ebook"));
        }

        [TestCase("ImportList:Favorites")]
        [TestCase("ImportListSync")]
        public async Task direct_request_should_upgrade_current_or_legacy_import_list_origin_on_the_same_provider_author(string listOrigin)
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AuthorName = "Frank Herbert",
                RequestedBy = listOrigin,
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                Version = 1
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            var id = await subject.EnqueueAsync(
                "gr:58",
                new MonitoringConfig
                {
                    CreateAudiobook = true
                },
                "UserInterface");

            Assert.That(id, Is.EqualTo(58));
            Assert.That(repositoryProxy.Active.RequestedBy, Is.EqualTo("UserInterface"));
            Assert.That(repositoryProxy.Active.AuthorName, Is.EqualTo("Frank Herbert"));
        }

        [Test]
        public async Task later_import_list_request_should_not_downgrade_direct_demand()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AuthorName = "Frank Herbert",
                RequestedBy = "UserInterface",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                Version = 1
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            var id = await subject.EnqueueAsync(
                "gr:58",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    RequestedBy = "ImportList:Favorites"
                },
                "ImportList");

            Assert.That(id, Is.EqualTo(58));
            Assert.That(repositoryProxy.Active.RequestedBy, Is.EqualTo("UserInterface"));
            Assert.That(repositoryProxy.Active.AudiobookRequestedBy, Is.EqualTo("UserInterface"));
            Assert.That(repositoryProxy.Active.EbookRequestedBy, Is.EqualTo("ImportList:Favorites"));
        }

        [Test]
        public async Task manual_request_for_previously_list_only_side_is_not_reused_as_a_failed_excluded_request()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var proxy = (RepositoryProxy)repository;
            proxy.Active = new PendingAuthorImport
            {
                Id = 58, ProviderId = "gr:58", RequestedBy = "UserInterface",
                AudiobookRequestedBy = "UserInterface", EbookRequestedBy = "ImportList:Favorites",
                OverallStatus = PendingImportStatus.Failed, AudiobookStatus = PendingImportStatus.Failed,
                EbookStatus = PendingImportStatus.Failed
            };
            var service = new PendingAuthorImportService(repository, DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(), LogManager.GetCurrentClassLogger());
            var id = await service.EnqueueAsync("gr:58", new MonitoringConfig { CreateAudiobook = true, CreateEbook = true }, "UserInterface");
            Assert.That(id, Is.Not.EqualTo(58));
            Assert.That(proxy.Inserted.EbookRequestedBy, Is.EqualTo("UserInterface"));
        }

        [Test]
        public async Task pending_imports_should_remain_scoped_to_the_exact_goodreads_author_id()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 58,
                ProviderId = "gr:58",
                AuthorName = "Frank Herbert",
                RequestedBy = "ImportList:Favorites",
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending,
                Version = 1
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            await subject.EnqueueAsync(
                "gr:580",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    RequestedBy = "UserInterface"
                },
                "UserInterface");

            Assert.That(repositoryProxy.Active.ProviderId, Is.EqualTo("gr:58"));
            Assert.That(repositoryProxy.Active.RequestedBy, Is.EqualTo("ImportList:Favorites"));
            Assert.That(repositoryProxy.Inserted.ProviderId, Is.EqualTo("gr:580"));
        }

        [Test]
        public async Task pending_import_should_preserve_distinct_media_tags_and_explicit_empty_sets()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            var subject = new PendingAuthorImportService(
                repository,
                authorService,
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    CreateEbook = true,
                    AudiobookTags = new HashSet<int> { 2, 1 },
                    EbookTags = new HashSet<int>(),
                    Tags = new HashSet<int> { 99 }
                },
                "test");

            Assert.That(repositoryProxy.Inserted.AudiobookTags, Is.EqualTo("[1,2]"));
            Assert.That(repositoryProxy.Inserted.EbookTags, Is.EqualTo("[]"));
            Assert.That(repositoryProxy.Inserted.Tags, Is.EqualTo("[99]"));
        }

        [Test]
        public async Task concurrent_pending_requests_should_union_tags_without_crossing_media_sides()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            var subject = new PendingAuthorImportService(
                repository,
                authorService,
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    CreateEbook = true,
                    AudiobookTags = new HashSet<int> { 1 },
                    EbookTags = new HashSet<int> { 20 }
                },
                "test");

            repositoryProxy.Active = repositoryProxy.Inserted;
            await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    AudiobookTags = new HashSet<int> { 2 }
                },
                "test");

            Assert.That(repositoryProxy.Active.AudiobookTags, Is.EqualTo("[1,2]"));
            Assert.That(repositoryProxy.Active.EbookTags, Is.EqualTo("[20]"));
        }

        [Test]
        public async Task pending_import_should_persist_and_merge_media_specific_book_searches()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            var subject = new PendingAuthorImportService(
                repository,
                authorService,
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            var firstId = await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    CreateEbook = false,
                    AudiobookMonitored = true,
                    AudiobookMonitorNewItems = NewItemMonitorTypes.None,
                    AudiobookBooksToSearch = new List<string> { "gr:1001" },
                    AudiobookBooksToMonitor = new List<string> { "gr:3001" }
                },
                "test");

            repositoryProxy.Active = repositoryProxy.Inserted;
            var secondId = await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    CreateEbook = true,
                    AudiobookMonitored = true,
                    AudiobookBooksToSearch = new List<string> { "GR:1001", "gr:1002" },
                    AudiobookBooksToMonitor = new List<string> { "GR:3001", "gr:3002" },
                    EbookBooksToSearch = new List<string> { "gr:2001" },
                    SearchForMissingBooks = true
                },
                "test");

            Assert.That(firstId, Is.EqualTo(123));
            Assert.That(secondId, Is.EqualTo(123));
            Assert.That(repositoryProxy.Updated, Is.SameAs(repositoryProxy.Active));
            Assert.That(repositoryProxy.Active.AudiobookBooksToSearch, Is.EqualTo("[\"gr:1001\",\"gr:1002\"]"));
            Assert.That(repositoryProxy.Active.AudiobookBooksToMonitor, Is.EqualTo("[\"gr:3001\",\"gr:3002\"]"));
            Assert.That(repositoryProxy.Active.AudiobookMonitored, Is.True);
            Assert.That(repositoryProxy.Active.AudiobookMonitorNewItems, Is.EqualTo(NewItemMonitorTypes.None));
            Assert.That(repositoryProxy.Active.EbookBooksToSearch, Is.EqualTo("[\"gr:2001\"]"));
            Assert.That(repositoryProxy.Active.SearchForMissingBooks, Is.True);
        }

        [Test]
        public async Task pending_import_should_keep_current_book_seed_separate_from_new_item_policy()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            var subject = new PendingAuthorImportService(
                repository,
                authorService,
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            await subject.EnqueueAsync(
                "gr:124",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    CreateEbook = true,
                    AudiobookMonitored = true,
                    AudiobookMonitorExistingMode = MonitorTypes.None,
                    AudiobookMonitorNewItems = NewItemMonitorTypes.All,
                    EbookMonitored = true,
                    EbookMonitorExistingMode = MonitorTypes.All,
                    EbookMonitorNewItems = NewItemMonitorTypes.None
                },
                "test");

            Assert.That(repositoryProxy.Inserted.AudiobookMonitored, Is.True);
            Assert.That(repositoryProxy.Inserted.AudiobookMonitorExistingMode, Is.EqualTo(MonitorTypes.None));
            Assert.That(repositoryProxy.Inserted.AudiobookMonitorNewItems, Is.EqualTo(NewItemMonitorTypes.All));
            Assert.That(repositoryProxy.Inserted.EbookMonitored, Is.True);
            Assert.That(repositoryProxy.Inserted.EbookMonitorExistingMode, Is.EqualTo(MonitorTypes.All));
            Assert.That(repositoryProxy.Inserted.EbookMonitorNewItems, Is.EqualTo(NewItemMonitorTypes.None));

            // A later exact request may widen only the current-book seed side. It
            // must not overwrite the independently saved new-item policy.
            repositoryProxy.Active = repositoryProxy.Inserted;
            await subject.EnqueueAsync(
                "gr:124",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    CreateEbook = false,
                    AudiobookMonitored = true,
                    AudiobookMonitorExistingMode = MonitorTypes.All,
                    AudiobookMonitorNewItems = NewItemMonitorTypes.None
                },
                "test");

            Assert.That(repositoryProxy.Active.AudiobookMonitorExistingMode, Is.EqualTo(MonitorTypes.All));
            Assert.That(repositoryProxy.Active.AudiobookMonitorNewItems, Is.EqualTo(NewItemMonitorTypes.All));
            Assert.That(repositoryProxy.Active.EbookMonitorExistingMode, Is.EqualTo(MonitorTypes.All));
            Assert.That(repositoryProxy.Active.EbookMonitorNewItems, Is.EqualTo(NewItemMonitorTypes.None));
            // Widening the monitor mode is the only change, and it is saved.
            Assert.That(repositoryProxy.FencedUpdateCount, Is.EqualTo(1));
        }

        [Test]
        public async Task concurrent_requests_should_retry_the_merge_without_losing_either_book_target()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            var subject = new PendingAuthorImportService(
                repository,
                authorService,
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 123,
                ProviderId = "gr:123",
                Version = 4,
                AudiobookStatus = PendingImportStatus.Pending,
                OverallStatus = PendingImportStatus.Pending,
                AudiobookBooksToMonitor = "[\"gr:first\"]"
            };

            var firstAttempt = true;
            repositoryProxy.TryUpdate = (_, _) =>
            {
                if (!firstAttempt)
                {
                    return true;
                }

                firstAttempt = false;
                repositoryProxy.Active = new PendingAuthorImport
                {
                    Id = 123,
                    ProviderId = "gr:123",
                    Version = 5,
                    AudiobookStatus = PendingImportStatus.Pending,
                    OverallStatus = PendingImportStatus.Pending,
                    AudiobookBooksToMonitor = "[\"gr:first\",\"gr:concurrent\"]"
                };
                return false;
            };

            var id = await subject.EnqueueAsync(
                "gr:123",
                new MonitoringConfig
                {
                    CreateAudiobook = true,
                    AudiobookBooksToMonitor = new List<string> { "gr:incoming" }
                },
                "test");

            Assert.That(id, Is.EqualTo(123));
            Assert.That(repositoryProxy.Active.AudiobookBooksToMonitor,
                Is.EqualTo("[\"gr:first\",\"gr:concurrent\",\"gr:incoming\"]"));
            Assert.That(repositoryProxy.Active.Version, Is.EqualTo(6));
        }

        [Test]
        [Timeout(1000)]
        public void retry_should_stop_if_the_pending_row_became_inactive_during_the_update()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.TryUpdate = (_, _) => false;
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());
            var item = new PendingAuthorImport
            {
                Id = 42,
                ProviderId = "gr:42",
                AudiobookStatus = PendingImportStatus.Pending,
                OverallStatus = PendingImportStatus.Pending
            };

            subject.ScheduleRetry(item, "not ready");

            Assert.That(repositoryProxy.Updated, Is.Null);
        }

        [Test]
        public void cancel_should_survive_a_stale_processing_retry()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 42,
                ProviderId = "gr:42",
                Version = 4,
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending
            };
            var staleProcessingItem = new PendingAuthorImport
            {
                Id = 42,
                ProviderId = "gr:42",
                Version = 4,
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending
            };
            var updateAttempt = 0;
            repositoryProxy.TryUpdate = (_, _) => ++updateAttempt == 1;
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            subject.Cancel(42);
            subject.ScheduleRetry(staleProcessingItem, "not ready");

            Assert.That(repositoryProxy.Active.OverallStatus, Is.EqualTo(PendingImportStatus.Failed));
            Assert.That(repositoryProxy.Active.LastError, Is.EqualTo("Cancelled by user"));
            Assert.That(repositoryProxy.Active.Version, Is.EqualTo(5));
            Assert.That(repositoryProxy.FencedUpdateCount, Is.EqualTo(1));
            Assert.That(repositoryProxy.UnfencedUpdateCount, Is.Zero);
        }

        [Test]
        public void cancel_should_make_a_stale_success_delete_miss_and_retain_the_cancelled_row()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 42,
                ProviderId = "gr:42",
                Version = 4,
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending
            };
            var staleProcessingItem = new PendingAuthorImport
            {
                Id = 42,
                ProviderId = "gr:42",
                Version = 4,
                AudiobookStatus = PendingImportStatus.Pending,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Pending
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            subject.Cancel(42);

            Assert.That(subject.TryDeleteIfUnchanged(staleProcessingItem), Is.False);
            Assert.That(repositoryProxy.Active.OverallStatus, Is.EqualTo(PendingImportStatus.Failed));
            Assert.That(repositoryProxy.Active.LastError, Is.EqualTo("Cancelled by user"));
            Assert.That(repositoryProxy.Active.Version, Is.EqualTo(5));
        }

        [Test]
        public void retry_now_should_refetch_after_a_version_miss_and_preserve_concurrent_request_data()
        {
            var repository = DispatchProxy.Create<IPendingAuthorImportRepository, RepositoryProxy>();
            var repositoryProxy = (RepositoryProxy)repository;
            repositoryProxy.Active = new PendingAuthorImport
            {
                Id = 42,
                ProviderId = "gr:42",
                Version = 7,
                AudiobookStatus = PendingImportStatus.Failed,
                EbookStatus = PendingImportStatus.NotRequested,
                OverallStatus = PendingImportStatus.Failed,
                AudiobookBooksToSearch = "[\"gr:first\"]"
            };
            var firstAttempt = true;
            repositoryProxy.TryUpdate = (_, _) =>
            {
                if (!firstAttempt)
                {
                    return true;
                }

                firstAttempt = false;
                repositoryProxy.Active = new PendingAuthorImport
                {
                    Id = 42,
                    ProviderId = "gr:42",
                    Version = 8,
                    AudiobookStatus = PendingImportStatus.Failed,
                    EbookStatus = PendingImportStatus.NotRequested,
                    OverallStatus = PendingImportStatus.Failed,
                    AudiobookBooksToSearch = "[\"gr:first\",\"gr:concurrent\"]"
                };
                return false;
            };
            var subject = new PendingAuthorImportService(
                repository,
                DispatchProxy.Create<IAuthorService, AuthorServiceProxy>(),
                new RecordingEventAggregator(),
                LogManager.GetCurrentClassLogger());

            subject.RetryNow(42);

            Assert.That(repositoryProxy.Active.OverallStatus, Is.EqualTo(PendingImportStatus.Retrying));
            Assert.That(repositoryProxy.Active.AudiobookBooksToSearch, Is.EqualTo("[\"gr:first\",\"gr:concurrent\"]"));
            Assert.That(repositoryProxy.Active.Version, Is.EqualTo(9));
            Assert.That(repositoryProxy.FencedUpdateCount, Is.EqualTo(2));
            Assert.That(repositoryProxy.UnfencedUpdateCount, Is.Zero);
        }

        [Test]
        public void metadata_refusal_does_not_restore_a_cancelled_request_with_a_stale_author_checkpoint([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                const string providerId = "hc:9001";
                var events = new RecordingEventAggregator();
                var repository = new PendingAuthorImportRepository(database, events);
                var authorWrites = 0;
                var row = repository.Insert(new PendingAuthorImport
                {
                    ProviderId = providerId,
                    ProviderPrefix = "hc",
                    CreatedAt = DateTime.UtcNow,
                    NextAttemptAt = DateTime.UtcNow,
                    OverallStatus = PendingImportStatus.Failed,
                    AudiobookStatus = PendingImportStatus.NotRequested,
                    EbookStatus = PendingImportStatus.NotRequested
                });
                var author = new Author
                {
                    Id = 42, Name = "Author",
                    AddOptions = new AddAuthorOptions
                    {
                        AwaitingMetadata = true, AudiobookAwaitingMetadata = true,
                        AudiobookSetupPending = true, AudiobookMonitor = MonitorTypes.All,
                        AudiobookSetupPendingImportId = row.Id
                    }
                };
                var authors = Proxy<IAuthorService>((method, args) =>
                {
                    if (method.Name is nameof(IAuthorService.FindByProviderId) or nameof(IAuthorService.GetAuthor)) return author;
                    Assert.That(method.Name, Is.EqualTo(nameof(IAuthorService.SetAddOptions)));
                    authorWrites++;
                    author = (Author)args[0];
                    return null;
                });
                var service = new PendingAuthorImportService(repository, authors, events, LogManager.GetCurrentClassLogger());
                service.Handle(new AuthorSetupMetadataRefusedEvent(author, providerId,
                    new AuthorTerminalException("author_provider_record_missing", providerId, null, "Declared stop", false)));

                Assert.That(repository.GetAll().Count, Is.EqualTo(1));
                Assert.That(authorWrites, Is.Zero);
                service.Cancel(row.Id);
                Assert.That(author.AddOptions, Is.Null);
                service.Cancel(row.Id);
                Assert.That(authorWrites, Is.EqualTo(1));
            });
        }
    }
}
