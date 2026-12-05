using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chaptarr.Api.V1.PendingImport;
using Chaptarr.Core.Test.Common;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Commands;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Books.Services;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.RootFolders;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Books
{
    public partial class AuthorSyncOptionsFixture
    {
        [Test]
        public void pending_initial_scan_cannot_apply_setup_after_cancel_commits([Values] bool postgres,
            [Values("folder", "skipped", "retry")] string route)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database) { Available = false };
                var request = h.Request("audiobook", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                var pending = h.Pending.GetByProviderId("hc:123456");
                var queueRows = new PendingAuthorImportRepository(database, h.Events);
                var cancel = new PendingAuthorImportController(null, h.Pending, h.Authors, null, null, h.Roots, null, h.Logger);
                var cancelled = false;
                int authorId = 0;

                void CancelAfterRead(Author snapshot)
                {
                    Assert.That(snapshot.AddOptions?.AwaitingMetadata, Is.False);
                    Assert.That(snapshot.AddOptions?.SearchForMissingBooks, Is.True);
                    Assert.That(snapshot.AddOptions?.AudiobookSetupPendingImportId, Is.EqualTo(pending.Id));
                    Assert.That(queueRows.Get(pending.Id).IsActive(), Is.True);
                    authorId = snapshot.Id;
                    var result = Task.Run(() => cancel.Cancel(pending.Id)).GetAwaiter().GetResult();
                    Assert.That(result.Result, Is.TypeOf<OkObjectResult>());
                    Assert.That(h.AuthorRows.Get(authorId).AddOptions, Is.Null);
                    Assert.That(h.SearchTargets, Is.Empty);
                    cancelled = true;
                }

                var scanAuthorReads = Proxy<IAuthorService>((method, args) =>
                {
                    var result = method.Invoke(h.Authors, args);
                    if (!cancelled && method.Name is nameof(IAuthorService.GetAuthors) or nameof(IAuthorService.GetExistingAuthors))
                        CancelAfterRead(((List<Author>)result).Single());
                    return result;
                });
                var recentBooks = new BookAddedService(new NzbDrone.Common.Cache.CacheManager(), h.Queue, h.Books, h.Logger);
                var handler = new AuthorScannedHandler(new BookMonitoredService(h.Authors, h.Books, h.Logger), scanAuthorReads,
                    h.Queue, recentBooks, h.Events, h.Logger, h.Books, h.Pending);
                var events = (InterfaceProxy)(object)h.Events;
                var publish = events.Handler;
                events.Handler = (method, args) =>
                {
                    if (args[0] is AuthorScannedEvent scanned)
                    {
                        handler.Handle(scanned);
                        return null;
                    }
                    return publish(method, args);
                };
                var disk = Proxy<IDiskProvider>((method, args) => method.Name == nameof(IDiskProvider.FolderExists)
                    ? (string)args[0] == h.AudioRoot.Path : throw new NotSupportedException(method.Name));
                var scanner = new DiskScanService(null, disk, null, null, null, null, null, scanAuthorReads, h.Roots, null, h.Queue, h.Events, h.Logger);

                Set(h.Pending, "_repository", Proxy<IPendingAuthorImportRepository>((method, args) =>
                {
                    if (method.Name == nameof(IPendingAuthorImportRepository.TryDelete) && !cancelled)
                    {
                        if (route == "folder")
                        {
                            h.QueueDiskScan(h.Commands.OfType<RefreshAuthorCommand>().Single());
                            scanner.Execute(h.Commands.OfType<RescanFoldersCommand>().Single());
                        }
                        else
                        {
                            var snapshot = h.AuthorRows.FindByHardcoverId(pending.ProviderId);
                            if (route == "skipped")
                            {
                                CancelAfterRead(snapshot);
                                handler.Handle(new AuthorScanSkippedEvent(snapshot, AuthorScanSkippedReason.NoFolderEvidence));
                            }
                            else
                            {
                                snapshot.AddOptions.InitialFormatSyncNotBefore = DateTime.UtcNow.AddSeconds(-1);
                                h.Authors.SetAddOptions(snapshot);
                                handler.Execute(new BulkSyncFormatMonitoringCommand(new List<int> { snapshot.Id }) { InitialSetupAttempt = 1 });
                            }
                        }
                    }
                    return method.Invoke(queueRows, args);
                }));

                h.Available = true;
                h.ProcessPending();

                Assert.That(cancelled, Is.True, "The cancellation must complete after the scan read and before setup consumption.");
                Assert.That(h.SearchTargets, Is.Empty);
                Assert.That(h.AuthorRows.Get(authorId).AddOptions, Is.Null);
                Assert.That(h.BookRows.GetBooks(authorId).Any(book => book.IsMonitored()), Is.False);
                Assert.That(h.Commands.OfType<BookSearchCommand>(), Is.Empty);
            });
        }

        [Test]
        public void an_old_folder_scan_cannot_consume_setup_after_the_author_folder_changes([Values] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var request = h.Request("audiobook", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                var scanned = h.AuthorRows.Get(h.Author.Id);
                var moved = h.AuthorRows.Get(scanned.Id);
                moved.AudiobookPath = System.IO.Path.Combine(h.AudioRoot.Path, "New Folder");
                h.Authors.UpdateAuthor(moved);
                Assert.That(h.AuthorRows.Get(scanned.Id).AudiobookPath, Is.EqualTo(moved.AudiobookPath));
                Assert.That(moved.AudiobookPath, Is.Not.EqualTo(scanned.AudiobookPath));
                h.Commands.Clear();

                h.Events.PublishEvent(new AuthorScannedEvent(scanned));

                Assert.That(h.SearchTargets, Is.Empty);
                Assert.That(h.AuthorRows.Get(scanned.Id).AddOptions?.SearchForMissingBooks, Is.True);
                Assert.That(h.Commands, Is.Empty);
                ScanSetupDuringScheduledRefresh(h, database, moved.AudiobookPath);
                Assert.That(h.SearchTargets, Has.Count.EqualTo(1));
                Assert.That(h.AuthorRows.Get(scanned.Id).AddOptions, Is.Null);
            });
        }

        [Test]
        public void a_skipped_scan_keeps_setup_pending_when_the_media_scope_narrows([Values] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var request = h.Request("both", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                var saved = h.AuthorRows.Get(h.Author.Id);
                Assert.That(saved.AddOptions.GetInitialScanMediaType(), Is.EqualTo("all"));
                h.Roots.All().Add(new RootFolder { Id = 10, Path = saved.AudiobookPath, FolderType = FolderType.Ebook });
                h.Roots.All().Add(new RootFolder { Id = 11, Path = saved.EbookPath, FolderType = FolderType.Audiobook });

                AuthorScanSkippedEvent skipped = null;
                var aggregator = (InterfaceProxy)(object)h.Events;
                var publish = aggregator.Handler;
                aggregator.Handler = (method, args) =>
                {
                    if (args[0] is AuthorScanSkippedEvent scanSkipped) skipped = scanSkipped;
                    return publish(method, args);
                };
                h.QueueDiskScan(h.Commands.OfType<RefreshAuthorCommand>().Single());
                Assert.That(skipped?.Reason, Is.EqualTo(AuthorScanSkippedReason.NoFolderEvidence));
                Assert.That(h.Commands.OfType<RescanFoldersCommand>(), Is.Empty);
                h.Commands.Clear();

                saved = h.AuthorRows.Get(saved.Id);
                saved.AddOptions.EbookMonitor = null;
                saved.AddOptions.EbookSetupPending = false;
                saved.AddOptions.CancelInitialSearch(audiobookSetup: false, ebookSetup: true);
                h.Authors.SetAddOptions(saved);
                Assert.That(saved.AddOptions.GetInitialScanMediaType(), Is.EqualTo("audiobook"));
                var handler = new AuthorScannedHandler(new BookMonitoredService(h.Authors, h.Books, h.Logger), h.Authors,
                    h.Queue, Proxy<IBookAddedService>((_, _) => null), h.Events, h.Logger, h.Books, h.Pending);

                handler.Handle(skipped);

                Assert.That(h.SearchTargets, Is.Empty);
                Assert.That(h.Commands, Is.Empty);
                Assert.That(h.AuthorRows.Get(saved.Id).AddOptions?.SearchForMissingBooks, Is.True);
                ScanSetupDuringScheduledRefresh(h, database, saved.AudiobookPath);
                Assert.That(h.SearchTargets, Has.Count.EqualTo(1));
                Assert.That(h.AuthorRows.Get(saved.Id).AddOptions, Is.Null);
            });
        }

        [Test]
        public void scan_respects_a_committed_cancel_before_the_author_cleanup([Values] bool postgres,
            [Values("all", "audiobook", "ebook", "worker-cleanup", "delete", "delete-active")] string scenario,
            [Values("folder", "skipped", "retry")] string route)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database) { Available = false };
                var cancelOneFormat = scenario is "audiobook" or "ebook" or "worker-cleanup";
                var cancelledSide = scenario == "ebook" ? BookMediaType.Ebook : BookMediaType.Audiobook;
                var remainingSide = cancelledSide == BookMediaType.Audiobook ? "ebook" : "audiobook";
                var request = h.Request(cancelOneFormat ? "both" : "audiobook", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                var pending = h.Pending.GetByProviderId("hc:123456");
                var rows = new PendingAuthorImportRepository(database, h.Events);
                var reachedGap = false;
                Set(h.Pending, "_repository", Proxy<IPendingAuthorImportRepository>((method, args) =>
                {
                    if (method.Name == nameof(IPendingAuthorImportRepository.TryDelete) && !reachedGap)
                    {
                        var author = h.AuthorRows.FindByHardcoverId(pending.ProviderId);
                        if (scenario == "delete")
                        {
                            var incomplete = rows.Get(pending.Id);
                            incomplete.OverallStatus = PendingImportStatus.PartialSuccess;
                            incomplete.AudiobookStatus = PendingImportStatus.PartialSuccess;
                            Assert.That(rows.TryUpdateRequest(incomplete, incomplete.Version), Is.True);
                            h.Pending.Delete(pending.Id);
                        }
                        else if (scenario == "delete-active")
                        {
                            Assert.That(rows.Get(pending.Id).IsActive(), Is.True);
                            h.Pending.Delete(pending.Id);
                        }
                        else if (cancelOneFormat)
                        {
                            var edited = author.ShallowClone();
                            if (cancelledSide == BookMediaType.Audiobook)
                            {
                                edited.AudiobookRootFolderPath = null;
                                edited.AudiobookQualityProfileId = null;
                            }
                            else
                            {
                                edited.EbookRootFolderPath = null;
                                edited.EbookQualityProfileId = null;
                            }

                            var events = (InterfaceProxy)(object)h.Events;
                            var publish = events.Handler;
                            events.Handler = (eventMethod, eventArgs) =>
                            {
                                if (eventArgs[0] is AuthorEditedEvent change)
                                {
                                    var saved = h.AuthorRows.Get(change.Author.Id);
                                    Assert.That(saved.HasMediaTypeSettings(cancelledSide), Is.False);
                                    h.Pending.Handle(change);
                                }
                                return publish(eventMethod, eventArgs);
                            };
                            try
                            {
                                h.Authors.UpdateAuthor(edited);
                            }
                            finally
                            {
                                events.Handler = publish;
                            }
                        }
                        else
                        {
                            h.Pending.Cancel(pending.Id);
                        }
                    }

                    var result = method.Invoke(rows, args);
                    if (method.Name == nameof(IPendingAuthorImportRepository.TryUpdateRequest) &&
                        result is true && args[0] is PendingAuthorImport { } updated &&
                        updated.LastError?.StartsWith("Cancelled", StringComparison.Ordinal) == true)
                    {
                        var savedRequest = rows.Get(pending.Id);
                        Assert.That(cancelledSide == BookMediaType.Audiobook ? savedRequest.HasAudiobook() : savedRequest.HasEbook(), Is.False);
                        var setup = h.Author.AddOptions;
                        Assert.That(cancelledSide == BookMediaType.Audiobook ? setup?.AudiobookSetupPendingImportId : setup?.EbookSetupPendingImportId,
                            Is.EqualTo(pending.Id));
                        reachedGap = true;
                        if (scenario == "worker-cleanup")
                        {
                            var stale = h.Author;
                            var finished = rows.Get(pending.Id);
                            finished.EbookStatus = PendingImportStatus.Succeeded;
                            Assert.That(h.Pending.TryDeleteIfUnchanged(finished, stale), Is.True);
                            Assert.That(h.Pending.TryDeleteIfUnchanged(finished, stale), Is.False);
                            Assert.That(h.Author.AddOptions?.EbookSetupPendingImportId, Is.EqualTo(pending.Id));
                        }
                        var scanned = h.AuthorRows.Get(h.Author.Id);
                        if (route == "folder")
                        {
                            ScanFolders(h, scanned.GetScanPaths(scanned.AddOptions.GetInitialScanMediaType()), authorIds: new List<int> { scanned.Id });
                        }
                        else
                        {
                            var handler = new AuthorScannedHandler(new BookMonitoredService(h.Authors, h.Books, h.Logger), h.Authors,
                                h.Queue, Proxy<IBookAddedService>((_, _) => null), h.Events, h.Logger, h.Books, h.Pending);
                            if (route == "skipped")
                            {
                                handler.Handle(new AuthorScanSkippedEvent(scanned, AuthorScanSkippedReason.NoFolderEvidence));
                            }
                            else
                            {
                                scanned.AddOptions.InitialFormatSyncNotBefore = DateTime.UtcNow.AddSeconds(-1);
                                h.Authors.SetAddOptions(scanned);
                                handler.Execute(new BulkSyncFormatMonitoringCommand(new List<int> { scanned.Id }) { InitialSetupAttempt = 1 });
                            }
                        }
                    }

                    return result;
                }));

                h.Available = true;
                h.ProcessPending();

                Assert.That(reachedGap, Is.True);
                if (route == "skipped" && cancelOneFormat && scenario != "worker-cleanup")
                {
                    Assert.That(h.Commands.OfType<MissingBookSearchCommand>(), Is.Empty);
                    Assert.That(h.Author.AddOptions.GetInitialScanMediaType(), Is.EqualTo(remainingSide));
                    ScanFolders(h, h.Author.GetScanPaths(remainingSide), authorIds: new List<int> { h.Author.Id });
                }

                Assert.That(h.AuthorRows.Get(h.Author.Id).AddOptions, Is.Null);
                Assert.That(h.BookRows.GetBooks(h.Author.Id).Where(book => book.MediaType == cancelledSide).Any(book => book.IsMonitored()), Is.False);
                Assert.That(h.Commands.OfType<MissingBookSearchCommand>().Select(command => command.MediaType),
                    Is.EqualTo(cancelOneFormat ? new[] { remainingSide } : Array.Empty<string>()));
            });
        }

        [Test]
        public void failed_owner_read_arms_a_setup_retry_only_after_a_covering_scan([Values] bool postgres, [Values] bool covering)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database) { Available = false };
                var request = h.Request("both", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                var pending = h.Pending.GetByProviderId("hc:123456");
                var rows = new PendingAuthorImportRepository(database, h.Events);
                var failing = false;
                var sawReadFailure = false;
                var exercised = false;
                Set(h.Pending, "_repository", Proxy<IPendingAuthorImportRepository>((method, args) =>
                {
                    if (failing && method.Name == nameof(IPendingAuthorImportRepository.Find) && (int)args[0] == pending.Id)
                    {
                        sawReadFailure = true;
                        throw new InvalidOperationException("Owner row is temporarily unreadable");
                    }

                    if (method.Name == nameof(IPendingAuthorImportRepository.TryDelete) && !exercised)
                    {
                        exercised = true;
                        var author = h.AuthorRows.FindByHardcoverId(pending.ProviderId);
                        Assert.That(author.AddOptions.GetInitialScanMediaType(), Is.EqualTo("all"));
                        failing = true;
                        try
                        {
                            var folders = covering ? author.GetScanPaths("all") : new List<string> { author.EbookPath };
                            ScanFolders(h, folders, authorIds: new List<int> { author.Id });
                        }
                        finally
                        {
                            failing = false;
                        }
                    }

                    return method.Invoke(rows, args);
                }));

                h.Available = true;
                h.ProcessPending();

                Assert.That(exercised && sawReadFailure, Is.True);
                var saved = h.AuthorRows.Get(h.Author.Id).AddOptions;
                Assert.That(saved.AudiobookSetupPending, Is.True);
                Assert.That(saved.EbookSetupPending, Is.True);
                Assert.That(h.Commands.OfType<MissingBookSearchCommand>(), Is.Empty);

                if (!covering)
                {
                    Assert.That(saved.InitialFormatSyncNotBefore, Is.Null);
                    Assert.That(h.AuthorRows.GetDueInitialFormatSync(DateTime.UtcNow.AddMinutes(10)), Is.Empty);
                    return;
                }

                Assert.That(saved.InitialFormatSyncFailureCount, Is.EqualTo(1));
                Assert.That(saved.InitialFormatSyncNotBefore, Is.InRange(DateTime.UtcNow, DateTime.UtcNow.AddSeconds(75)));

                var due = h.AuthorRows.Get(h.Author.Id);
                due.AddOptions.InitialFormatSyncFailureCount = 3;
                due.AddOptions.InitialFormatSyncNotBefore = DateTime.UtcNow.AddSeconds(-1);
                h.Authors.SetAddOptions(due);
                var handler = new AuthorScannedHandler(new BookMonitoredService(h.Authors, h.Books, h.Logger), h.Authors,
                    h.Queue, Proxy<IBookAddedService>((_, _) => null), h.Events, h.Logger, h.Books, h.Pending);
                FormatRetryTick(h, database);
                var retry = h.Commands.OfType<BulkSyncFormatMonitoringCommand>().Single();
                failing = true;
                sawReadFailure = false;
                handler.Execute(retry);
                Assert.That(sawReadFailure, Is.True);
                var rescheduled = h.AuthorRows.Get(due.Id);
                Assert.That(rescheduled.AddOptions.InitialFormatSyncFailureCount, Is.EqualTo(4));
                Assert.That(rescheduled.AddOptions.InitialFormatSyncNotBefore,
                    Is.InRange(DateTime.UtcNow.AddMinutes(3), DateTime.UtcNow.AddMinutes(6.1)));

                failing = false;
                handler.Execute(retry);
                Assert.That(h.Commands.OfType<MissingBookSearchCommand>(), Is.Empty, "A stale retry command must honor the newer deadline.");
                rescheduled.AddOptions.InitialFormatSyncNotBefore = DateTime.UtcNow.AddSeconds(-1);
                h.Authors.SetAddOptions(rescheduled);
                handler.Execute(retry);
                Assert.That(h.AuthorRows.Get(due.Id).AddOptions, Is.Null);
                Assert.That(h.SearchTargets, Has.Count.EqualTo(1));
            });
        }

        [Test]
        public void a_failed_withdrawal_save_cannot_restore_a_committed_cancellation([Values] bool postgres, [Values] bool skipped)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database) { Available = false };
                var request = h.Request("both", false);
                request.SearchForMissingBooks = true;
                h.Import(request);
                var pending = h.Pending.GetByProviderId("hc:123456");
                var rows = new PendingAuthorImportRepository(database, h.Events);
                var failed = false;
                var exercised = false;

                var writes = Proxy<IAuthorService>((method, args) =>
                {
                    var result = method.Invoke(h.Authors, args);
                    if (method.Name == nameof(IAuthorService.SetAddOptions) && !failed)
                    {
                        failed = true;
                        throw new InvalidOperationException("Connection lost after saving withdrawal");
                    }
                    return result;
                });

                Set(h.Pending, "_repository", Proxy<IPendingAuthorImportRepository>((method, args) =>
                {
                    if (method.Name == nameof(IPendingAuthorImportRepository.TryDelete) && !exercised)
                    {
                        exercised = true;
                        var savedRequest = rows.Get(pending.Id);
                        savedRequest.AudiobookStatus = PendingImportStatus.NotRequested;
                        Assert.That(rows.TryUpdateRequest(savedRequest, savedRequest.Version), Is.True);
                        var author = h.AuthorRows.Get(h.Author.Id);
                        var folders = author.GetScanPaths("all");
                        Set(h.Pending, "_authorService", writes);
                        try
                        {
                            if (skipped)
                            {
                                var handler = new AuthorScannedHandler(new BookMonitoredService(h.Authors, h.Books, h.Logger), h.Authors,
                                    h.Queue, Proxy<IBookAddedService>((_, _) => null), h.Events, h.Logger, h.Books, h.Pending);
                                handler.Handle(new AuthorScanSkippedEvent(author, AuthorScanSkippedReason.NoFolderEvidence));
                            }
                            else
                            {
                                ScanFolders(h, folders, authorIds: new List<int> { author.Id });
                            }
                        }
                        finally
                        {
                            Set(h.Pending, "_authorService", h.Authors);
                        }
                    }

                    return method.Invoke(rows, args);
                }));

                h.Available = true;
                h.ProcessPending();

                Assert.That(exercised && failed, Is.True);
                var setup = h.AuthorRows.Get(h.Author.Id).AddOptions;
                Assert.That(setup.AudiobookSetupPendingImportId, Is.Null);
                Assert.That(setup.EbookSetupPendingImportId, Is.EqualTo(pending.Id));
                Assert.That(setup.InitialFormatSyncFailureCount, Is.EqualTo(skipped ? 0 : 1));
                Assert.That(setup.InitialFormatSyncNotBefore, skipped ? Is.Null : Is.Not.Null);
                Assert.That(h.Commands.OfType<MissingBookSearchCommand>(), Is.Empty);
            });
        }

        [Test]
        public void adding_a_second_format_invalidates_a_retry_from_the_first_folders([Values] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database);
                var first = h.Request("audiobook", false);
                first.SearchForMissingBooks = true;
                h.Import(first);
                var audio = h.AuthorRows.Get(h.Author.Id);
                Assert.That(audio.AddOptions.GetInitialScanMediaType(), Is.EqualTo("audiobook"));
                audio.AddOptions.InitialFormatSyncFailureCount = 3;
                audio.AddOptions.InitialFormatSyncNotBefore = DateTime.UtcNow.AddMinutes(-1);
                h.Authors.SetAddOptions(audio);
                Assert.That(h.AuthorRows.GetDueInitialFormatSync(DateTime.UtcNow), Is.EqualTo(new[] { audio.Id }));
                h.Commands.Clear();

                h.Import(h.Request("ebook", false));

                var both = h.AuthorRows.Get(audio.Id);
                Assert.That(both.AddOptions.GetInitialScanMediaType(), Is.EqualTo("all"));
                Assert.That(both.AddOptions.InitialFormatSyncNotBefore, Is.Null);
                FormatRetryTick(h, database);
                Assert.That(h.Commands.OfType<BulkSyncFormatMonitoringCommand>(), Is.Empty);
                Assert.That(h.Commands.OfType<MissingBookSearchCommand>(), Is.Empty);
                ScanFolders(h, both.GetScanPaths("all"), authorIds: new List<int> { both.Id });
                Assert.That(h.AuthorRows.Get(both.Id).AddOptions, Is.Null);
                Assert.That(h.Commands.OfType<MissingBookSearchCommand>().Single().MediaType, Is.EqualTo("audiobook"));
            });
        }

        [Test]
        public void author_import_does_not_restore_a_request_deleted_after_catalog_handoff([Values] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var h = new Harness(database) { Available = false };
                var first = h.Request("audiobook", false);
                first.SearchForMissingBooks = true;
                h.Import(first);
                var pending = h.Pending.GetByProviderId("hc:123456");
                var rows = new PendingAuthorImportRepository(database, h.Events);
                var deleted = false;
                var importStarted = false;

                async Task<Author> DeleteAfterCatalog(Task<Author> operation)
                {
                    var added = await operation;
                    Assert.That(added.Id, Is.Positive);
                    Assert.That(added.AddOptions?.AudiobookSetupPendingImportId, Is.EqualTo(pending.Id));
                    h.Pending.Delete(pending.Id);
                    Assert.That(h.Pending.Get(pending.Id), Is.Null);
                    Assert.That(h.AuthorRows.Get(added.Id).AddOptions?.AudiobookSetupPendingImportId, Is.Null);
                    deleted = true;
                    return added;
                }

                Set(h.Controller, "_authorLibraryService", Proxy<IAuthorLibraryService>((method, args) =>
                {
                    var result = method.Invoke(h.Library, args);
                    return method.Name == nameof(IAuthorLibraryService.AddAuthorAsync) ? DeleteAfterCatalog((Task<Author>)result) : result;
                }));
                Set(h.Pending, "_repository", Proxy<IPendingAuthorImportRepository>((method, args) =>
                {
                    if (!importStarted && method.Name == nameof(IPendingAuthorImportRepository.TryDelete))
                    {
                        importStarted = true;
                        Assert.That(h.AuthorRows.Get(h.Author.Id).AddOptions?.AudiobookSetupPendingImportId, Is.EqualTo(pending.Id));
                        var ebook = h.Request("ebook", false);
                        ebook.SearchForMissingBooks = true;
                        h.Import(ebook);
                    }
                    return method.Invoke(rows, args);
                }));
                h.Available = true;
                h.ProcessPending();

                Assert.That(deleted, Is.True);
                var saved = h.AuthorRows.Get(h.Author.Id);
                Assert.That(saved.AddOptions?.AudiobookSetupPendingImportId, Is.Null);
                Assert.That(saved.AddOptions?.AudiobookSetupSearchForMissingBooks, Is.False);
                ScanFolders(h, saved.GetScanPaths("ebook"), authorIds: new List<int> { saved.Id });
                Assert.That(h.Commands.OfType<MissingBookSearchCommand>().Single().MediaType, Is.EqualTo("ebook"));
            });
        }

        private static void ScanSetupDuringScheduledRefresh(Harness h, IMainDatabase database, string folder)
        {
            HydrationRefresh(h, database, h.Info, RescanAfterRefreshType.Never).Execute(new RefreshAuthorCommand
            {
                RefreshMetadata = false,
                Trigger = CommandTrigger.Scheduled
            });

            var scan = h.Commands.OfType<RescanFoldersCommand>().Single();
            Assert.That(scan.Folders, Is.EqualTo(new[] { folder }));
            Assert.That(scan.MediaType, Is.EqualTo("audiobook"));
            Assert.That(scan.Filter, Is.EqualTo(FilterFilesType.Matched));
            ScanFolders(h, scan.Folders, authorIds: scan.AuthorIds);
        }
    }
}
