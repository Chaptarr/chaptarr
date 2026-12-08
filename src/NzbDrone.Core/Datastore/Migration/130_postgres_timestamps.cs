using System.Linq;
using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    [Migration(130)]
    public class postgres_timestamps : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            BeginConversion();

            ConvertTimestamps("ABSLookupHistory", "LastChecked", "CreatedAt");
            ConvertTimestamps("ABSRateLimit", "Date", "LastRequestTime");
            ConvertTimestamps("ApplicationStatus", "InitialFailure", "MostRecentFailure", "DisabledTill");
            ConvertTimestamps("AuthorSyncMetadata", "LastSyncAttempt", "LastSuccessfulSync", "NextSyncNotBefore");
            ConvertTimestamps("AuthorSyncQueue", "CreatedAt", "ProcessedAt");
            ConvertTimestamps("Authors", "Born", "Died", "LastUpdated", "Added", "LastInfoSync");
            ConvertTimestamps("Blacklist", "Date", "PublishedDate");
            ConvertTimestamps("Blocklist", "Date", "PublishedDate");
            ConvertTimestamps("BookFiles", "Modified", "DateAdded", "LastMatchAttempt");
            ConvertTimestamps("Books", "LastInfoSync", "LastDiskSync", "LastSearchTime", "ReleaseDate", "Added", "LastUpdated");
            ConvertTimestamps("Commands", "QueuedAt", "StartedAt", "EndedAt", "LastProgressAt");
            ConvertTimestamps("ConversionJobs", "CreatedAt", "UpdatedAt", "StartedAt", "HeartbeatAt", "CompletedAt");
            ConvertTimestamps("DownloadClientFileSnapshots", "CreatedAt", "LastUpdated");
            ConvertTimestamps("DownloadClientStatus", "InitialFailure", "MostRecentFailure", "DisabledTill");
            ConvertTimestamps("DownloadHistory", "Date");
            ConvertTimestamps("Editions", "ReleaseDate", "LastUpdated");
            ConvertTimestamps("ExtraFiles", "Added", "LastUpdated");
            ConvertTimestamps("HardcoverLibraryImportListState", "CursorUpdatedAt", "LastFullSyncAt", "CreatedAt", "UpdatedAt");
            ConvertTimestamps("History", "Date");
            ConvertTimestamps("ImportListBookIdentityCache", "CreatedAt", "UpdatedAt");
            ConvertTimestamps("ImportListStatus", "InitialFailure", "MostRecentFailure", "DisabledTill", "LastInfoSync");
            ConvertTimestamps("IndexerStatus", "InitialFailure", "MostRecentFailure", "DisabledTill", "CookiesExpirationDate");
            ConvertTimestamps("MamUnsatisfiedSlotReservations", "ReservedUtc", "ConfirmedUtc");
            ConvertTimestamps("MetadataFiles", "LastUpdated", "Added");
            ConvertTimestamps("NarratorMetadata", "Born", "Died", "LastInfoSync");
            ConvertTimestamps("Narrators", "LastInfoSync", "Added");
            ConvertTimestamps("NotificationStatus", "InitialFailure", "MostRecentFailure", "DisabledTill");
            ConvertTimestamps("OtherFiles", "Added", "LastUpdated");
            ConvertTimestamps("PendingAuthorImport", "CreatedAt", "UpdatedAt", "LastAttemptAt", "NextAttemptAt", "LockedAt", "LeaseExpiresAt");
            ConvertTimestamps("PendingImport", "CreatedAt", "LastAttemptAt", "NextRetryAt", "CompletedAt");
            ConvertTimestamps("PendingReleases", "Added");
            ConvertTimestamps("ProviderAliasIndex", "CreatedAt", "UpdatedAt");
            ConvertTimestamps("ScheduledTasks", "LastExecution", "LastDuration", "LastStartTime");
            ConvertTimestamps("Series", "LastUpdated");
            ConvertTimestamps("UpdateHistory", "Date");
            ConvertTimestamps("VersionInfo", "AppliedOn");
        }

        protected override void LogDbUpgrade()
        {
            BeginConversion();
            ConvertTimestamps("Logs", "Time");
            ConvertTimestamps("VersionInfo", "AppliedOn");
        }

        protected override void CacheDbUpgrade()
        {
            BeginConversion();
            ConvertTimestamps("HttpResponse", "LastRefresh", "Expiry");
            ConvertTimestamps("VersionInfo", "AppliedOn");
        }

        private void BeginConversion()
        {
            // Preserve saved clock values as UTC. We cannot infer original zones from old rows.
            // This setting affects only the migration transaction, not application connections.
            IfPostgres().Execute.Sql("SET LOCAL TIME ZONE 'UTC';");
        }

        private void ConvertTimestamps(string table, params string[] columns)
        {
            var changes = string.Join(", ", columns.Select(column => $"ALTER COLUMN \"{column}\" TYPE timestamptz"));
            IfPostgres().Execute.Sql($"ALTER TABLE \"{table}\" {changes};");
        }
    }
}
