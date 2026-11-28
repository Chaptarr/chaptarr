using System;
using Dapper;
using NLog;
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
        private static readonly string[] _tables = { "Editions", "Authors", "Books" };

        private readonly IMainDatabase _database;
        private readonly Logger _logger;

        public VacuumFtsIndexTables(IMainDatabase database, Logger logger)
        {
            _database = database;
            _logger = logger;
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
            // Each table is isolated so a timeout on one does not skip the rest.
            foreach (var table in _tables)
            {
                try
                {
                    connection.Execute($@"VACUUM ANALYZE ""{table}"";", commandTimeout: MigrationController.CommandTimeoutSeconds);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "VACUUM ANALYZE on {0} failed; skipping to next table", table);
                }
            }
        }
    }
}
