using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using NzbDrone.Core.Datastore;

namespace NzbDrone.Core.Books
{
    internal static class PendingAuthorImportRetryReason
    {
        public const string AuthorNotYetAvailable = "Author not yet available on metadata server";
    }

    public enum PendingImportStatus
    {
        NotRequested,
        Pending,
        InProgress,
        Retrying,
        PartialSuccess,
        Succeeded,
        Failed
    }

    public class RequestedNarration
    {
        public BookMediaType MediaType { get; set; } = BookMediaType.Audiobook;
        public string WorkProviderId { get; set; }
        public string EditionProviderId { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string SourceEditionId { get; set; }
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool RequireExactEdition { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public bool? MonitorBook { get; set; }
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int PinnedBookId { get; set; }
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int PinnedAuthorId { get; set; }
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool HasSeparateAudiobookSetup { get; set; }
        public List<string> NarratorNames { get; set; }
        public bool RequiresEdition { get; set; }
        public bool Search { get; set; }

        internal RequestedNarration Copy() => (RequestedNarration)MemberwiseClone();
    }

    public class PendingAuthorImport : ModelBase
    {
        // Core identification
        public string ProviderId { get; set; }
        public string ProviderPrefix { get; set; }
        public string AuthorName { get; set; }
        // Discovered author folder path (when known) to preserve existing folder structure
        public string DiscoveredAuthorFolderPath { get; set; }

        // Dual-instance status tracking
        public PendingImportStatus AudiobookStatus { get; set; }
        public PendingImportStatus EbookStatus { get; set; }
        public PendingImportStatus OverallStatus { get; set; }

        // Audiobook configuration. The author-side gate is a simple yes/no; new-item
        // policy is independent so an exact-book request cannot accidentally select
        // the old three-state "existing" mode.
        public bool? SyncMonitoredAcrossFormats { get; set; }
        public bool IsAuthorSettingsRequest { get; set; }

        public bool? AudiobookMonitored { get; set; }
        public NewItemMonitorTypes? AudiobookMonitorNewItems { get; set; }
        // One-time seed policy for books already in the imported catalog. This is
        // deliberately separate from the author gate and future/new-row policy.
        public MonitorTypes? AudiobookMonitorExistingMode { get; set; }
        public int? AudiobookQualityProfileId { get; set; }
        public int? AudiobookMetadataProfileId { get; set; }
        public string AudiobookRootFolderPath { get; set; }
        public string AudiobookBooksToAdd { get; set; } // JSON serialized List<string>; add without monitoring
        public string AudiobookBooksToMonitor { get; set; } // JSON serialized List<string>
        public string AudiobookBooksToSearch { get; set; } // JSON serialized List<string>
        public string AudiobookNarrations { get; set; } // JSON serialized List<RequestedNarration>
        public string AudiobookTags { get; set; } // JSON serialized HashSet<int>

        // Ebook configuration
        public bool? EbookMonitored { get; set; }
        public NewItemMonitorTypes? EbookMonitorNewItems { get; set; }
        // One-time seed policy for books already in the imported catalog.
        public MonitorTypes? EbookMonitorExistingMode { get; set; }
        public int? EbookQualityProfileId { get; set; }
        public int? EbookMetadataProfileId { get; set; }
        public string EbookRootFolderPath { get; set; }
        public string EbookBooksToAdd { get; set; } // JSON serialized List<string>; add without monitoring
        public string EbookBooksToMonitor { get; set; } // JSON serialized List<string>
        public string EbookBooksToSearch { get; set; } // JSON serialized List<string>
        public string EbookTags { get; set; } // JSON serialized HashSet<int>

        // Common fields
        public string Tags { get; set; } // JSON serialized HashSet<int>
        public bool SearchForMissingBooks { get; set; }
        public string LastSelectedMediaType { get; set; }

        // Tracking fields
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public DateTime? LastAttemptAt { get; set; }
        public DateTime NextAttemptAt { get; set; }
        public int AttemptCount { get; set; }
        public int MaxAttempts { get; set; }
        public string LastError { get; set; }

        // Source tracking
        public string RequestedBy { get; set; }
        public string AudiobookRequestedBy { get; set; }
        public string EbookRequestedBy { get; set; }
        public string ExplicitBookSearches { get; set; } // JSON serialized List<RequestedBookSearch>
        public string SourceApplication { get; set; }
        public string CorrelationId { get; set; }

        // Locking fields for concurrent access control
        public string LockedBy { get; set; }
        public DateTime? LockedAt { get; set; }
        public DateTime? LeaseExpiresAt { get; set; }
        public long Version { get; set; }

        // Helper methods
        public bool HasAudiobook()
        {
            return AudiobookStatus != PendingImportStatus.NotRequested;
        }

        public bool HasEbook()
        {
            return EbookStatus != PendingImportStatus.NotRequested;
        }

        public bool IsActive()
        {
            return OverallStatus == PendingImportStatus.Pending ||
                   OverallStatus == PendingImportStatus.InProgress ||
                   OverallStatus == PendingImportStatus.Retrying;
        }

        public bool IsComplete()
        {
            return OverallStatus == PendingImportStatus.PartialSuccess ||
                   OverallStatus == PendingImportStatus.Succeeded ||
                   OverallStatus == PendingImportStatus.Failed;
        }

        public void UpdateOverallStatus()
        {
            var audiobookDone = AudiobookStatus == PendingImportStatus.NotRequested ||
                               AudiobookStatus == PendingImportStatus.Succeeded ||
                               AudiobookStatus == PendingImportStatus.PartialSuccess ||
                               AudiobookStatus == PendingImportStatus.Failed;

            var ebookDone = EbookStatus == PendingImportStatus.NotRequested ||
                           EbookStatus == PendingImportStatus.Succeeded ||
                           EbookStatus == PendingImportStatus.PartialSuccess ||
                           EbookStatus == PendingImportStatus.Failed;

            var audiobookSuccess = AudiobookStatus == PendingImportStatus.NotRequested ||
                                  AudiobookStatus == PendingImportStatus.Succeeded;

            var ebookSuccess = EbookStatus == PendingImportStatus.NotRequested ||
                              EbookStatus == PendingImportStatus.Succeeded;

            if (audiobookDone && ebookDone)
            {
                if (AudiobookStatus == PendingImportStatus.PartialSuccess || EbookStatus == PendingImportStatus.PartialSuccess)
                {
                    OverallStatus = PendingImportStatus.PartialSuccess;
                }
                else if (audiobookSuccess && ebookSuccess)
                {
                    OverallStatus = PendingImportStatus.Succeeded;
                }
                else if (AudiobookStatus != PendingImportStatus.Succeeded &&
                         EbookStatus != PendingImportStatus.Succeeded)
                {
                    OverallStatus = PendingImportStatus.Failed;
                }
                else
                {
                    OverallStatus = PendingImportStatus.PartialSuccess;
                }
            }
            else if (AudiobookStatus == PendingImportStatus.InProgress ||
                    EbookStatus == PendingImportStatus.InProgress)
            {
                OverallStatus = PendingImportStatus.InProgress;
            }
            else
            {
                OverallStatus = PendingImportStatus.Retrying;
            }
        }
    }
}
