using Dapper;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Housekeeping.Housekeepers
{
    // Belt-and-suspenders companion to migration 130 (autovacuum tuning).
    // Runs VACUUM ANALYZE on the three tables that carry GIN full-text search
    // indexes so that any bloat accumulated before the migration is cleared on
    // the next housekeeping cycle, and so manual runs of housekeeping also
    // reclaim space.  VACUUM is a no-op on SQLite and cannot run inside a
    // transaction, so we skip non-Postgres backends and use a plain connection.
    public class VacuumFtsIndexTables : IHousekeepingTask
    {
        private readonly IMainDatabase _database;

        public VacuumFtsIndexTables(IMainDatabase database)
        {
            _database = database;
        }

        public void Clean()
        {
            if (_database.DatabaseType != DatabaseType.PostgreSQL)
            {
                return;
            }

            using var connection = _database.OpenConnection();

            // VACUUM cannot run inside a transaction block; execute each
            // statement on its own without wrapping in BeginTransaction().
            connection.Execute(@"VACUUM ANALYZE ""Editions"";", commandTimeout: MigrationController.CommandTimeoutSeconds);
            connection.Execute(@"VACUUM ANALYZE ""Authors"";", commandTimeout: MigrationController.CommandTimeoutSeconds);
            connection.Execute(@"VACUUM ANALYZE ""Books"";", commandTimeout: MigrationController.CommandTimeoutSeconds);
        }
    }
}
