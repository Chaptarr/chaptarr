using System;
using System.Collections.Generic;
using System.Threading;
using Chaptarr.Core.Test.Common;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Books;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.History;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Queue;

namespace Chaptarr.Core.Test.Queue
{
    [TestFixture]
    public class QueueServiceConcurrentRefreshFixture
    {
        [Test]
        public void slower_update_should_not_restore_an_item_a_newer_refresh_removed()
        {
            QueueService service = null;
            Thread refresh = null;
            var updating = false;

            var history = InterfaceProxy.Proxy<IHistoryService>((method, args) =>
            {
                // A full refresh without "download-a" arrives while the update for "download-b" is being built.
                if (updating && refresh == null)
                {
                    refresh = new Thread(() => service.Handle(new TrackedDownloadRefreshedEvent(new List<TrackedDownload>())));
                    refresh.Start();
                    refresh.Join(TimeSpan.FromMilliseconds(500));
                }

                return new List<EntityHistory>();
            });

            service = new QueueService(InterfaceProxy.Proxy<IEventAggregator>((method, args) => null),
                                       history,
                                       InterfaceProxy.Proxy<ICustomFormatCalculationService>((method, args) => new List<CustomFormat>()));

            service.Handle(new TrackedDownloadRefreshedEvent(new List<TrackedDownload> { Download("download-a") }));

            updating = true;
            service.Handle(new TrackedDownloadUpdatedEvent(Download("download-b")));
            Assert.That(refresh.Join(TimeSpan.FromSeconds(10)), Is.True);

            Assert.That(service.GetQueue(), Is.Empty);
        }

        private static TrackedDownload Download(string downloadId)
        {
            return new TrackedDownload
            {
                DownloadClient = 7,
                Protocol = DownloadProtocol.Torrent,
                IsTrackable = true,
                DownloadItem = new DownloadClientItem
                {
                    DownloadClientInfo = new DownloadClientItemClientInfo { Name = "Test Client" },
                    DownloadId = downloadId,
                    Title = downloadId,
                    TotalSize = 123,
                    RemainingSize = 100,
                    RemainingTime = TimeSpan.FromMinutes(10),
                    OutputPath = new OsPath("/downloads/test")
                },
                RemoteBook = new RemoteBook { Author = new Author { Id = 1, Name = "Author" } }
            };
        }
    }
}
