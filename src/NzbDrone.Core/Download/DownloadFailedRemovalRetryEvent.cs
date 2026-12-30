using NzbDrone.Common.Messaging;
using NzbDrone.Core.Download.TrackedDownloads;

namespace NzbDrone.Core.Download
{
    public class DownloadFailedRemovalRetryEvent : IEvent
    {
        public TrackedDownload TrackedDownload { get; }

        public DownloadFailedRemovalRetryEvent(TrackedDownload trackedDownload)
        {
            TrackedDownload = trackedDownload;
        }
    }
}
