using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.History;
using NzbDrone.Core.Messaging.Events;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Download
{
    [TestFixture]
    public class FailedDownloadServiceFailImportFixture
    {
        [Test]
        public void failing_an_import_publishes_a_regular_download_failure()
        {
            var events = new List<DownloadFailedEvent>();
            var tracked = Tracked("download-id");

            var failed = Subject(new List<EntityHistory> { Grab(901) }, events).FailImport(tracked, "wrong language");

            Assert.That(failed, Is.True);
            Assert.That(tracked.State, Is.EqualTo(TrackedDownloadState.DownloadFailed));
            var published = events.Single();
            Assert.Multiple(() =>
            {
                Assert.That(published.Message, Is.EqualTo("wrong language"));
                Assert.That(published.BookIds, Is.EqualTo(new[] { 901 }));
                Assert.That(published.TrackedDownload, Is.SameAs(tracked));

                // Blocklisting, redownload and client removal follow the user's failed-download settings.
                Assert.That(published.SkipRedownload, Is.False);
                Assert.That(published.SkipDownloadClientRemoval, Is.False);
            });
        }

        [TestCase(true, false, true)]
        [TestCase(false, false, true)]
        [TestCase(true, true, false)]
        public void failed_downloads_stay_pending_for_removal_until_removed(bool canBeRemoved, bool removed, bool expectedPending)
        {
            var events = new List<DownloadFailedEvent>();
            var tracked = Tracked("download-id");
            tracked.DownloadItem.CanBeRemoved = canBeRemoved;
            tracked.DownloadItem.Removed = removed;

            Subject(new List<EntityHistory> { Grab(901) }, events).FailImport(tracked, "wrong language");

            Assert.That(tracked.PendingFailedRemoval, Is.EqualTo(expectedPending));
        }

        [Test]
        public void downloads_not_grabbed_by_chaptarr_are_not_failed()
        {
            var events = new List<DownloadFailedEvent>();
            var tracked = Tracked("unknown");

            Assert.That(Subject(new List<EntityHistory>(), events).FailImport(tracked, "wrong language"), Is.False);
            Assert.That(events, Is.Empty);
            Assert.That(tracked.State, Is.Not.EqualTo(TrackedDownloadState.DownloadFailed));
        }

        [Test]
        public void missing_download_id_is_ignored()
        {
            var events = new List<DownloadFailedEvent>();
            Assert.That(Subject(new List<EntityHistory> { Grab(901) }, events).FailImport(Tracked(null), "x"), Is.False);
            Assert.That(Subject(new List<EntityHistory> { Grab(901) }, events).FailImport(null, "x"), Is.False);
            Assert.That(events, Is.Empty);
        }

        private static TrackedDownload Tracked(string downloadId) => new TrackedDownload
        {
            State = TrackedDownloadState.Importing,
            DownloadItem = new DownloadClientItem { DownloadId = downloadId, Title = "Book" }
        };

        private static EntityHistory Grab(int book) => new()
        {
            AuthorId = 7, BookId = book, DownloadId = "download-id", SourceTitle = "Book",
            EventType = EntityHistoryEventType.Grabbed, Data = new Dictionary<string, string>()
        };

        private static FailedDownloadService Subject(List<EntityHistory> grabs, List<DownloadFailedEvent> events) => new(
            Proxy<IHistoryService>((method, _) => method.Name == nameof(IHistoryService.Find)
                ? grabs
                : throw new NotSupportedException(method.Name)),
            Proxy<ITrackedDownloadService>((method, _) => throw new NotSupportedException(method.Name)),
            Proxy<IEventAggregator>((_, args) => { events.Add((DownloadFailedEvent)args[0]); return null; }));
    }
}
