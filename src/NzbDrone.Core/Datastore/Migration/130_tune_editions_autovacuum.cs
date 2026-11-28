using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // The Editions table carries several GIN full-text search indexes used by file
    // matching (idx_editions_fts, idx_editions_matching_title_fts, etc.).  On a
    // large library (~1.5M editions) the default autovacuum thresholds — 20% of
    // the table must change before a vacuum fires — mean the GIN indexes accumulate
    // bloat for hundreds of thousands of row-changes at a time.  When the indexes
    // become too bloated, FTS queries time out with:
    //
    //   Npgsql.NpgsqlException: Exception while reading from stream
    //   ---> System.TimeoutException: Timeout during reading attempt
    //   at NzbDrone.Core.Books.EditionFtsRepository.RecallBooksPostgres(...)
    //
    // Dropping the scale factors to 1% / 0.5% causes autovacuum to fire every
    // ~15,000 row-changes instead of every ~300,000, keeping the GIN indexes clean.
    // The same treatment is applied to Authors (idx_authors_fts) and Books
    // (idx_books_series_fts) for the same reason.
    [Migration(130)]
    public class tune_editions_autovacuum : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            IfPostgres().Execute.Sql(@"
                ALTER TABLE ""Editions"" SET (
                    autovacuum_vacuum_scale_factor = 0.01,
                    autovacuum_analyze_scale_factor = 0.005
                );

                ALTER TABLE ""Authors"" SET (
                    autovacuum_vacuum_scale_factor = 0.01,
                    autovacuum_analyze_scale_factor = 0.005
                );

                ALTER TABLE ""Books"" SET (
                    autovacuum_vacuum_scale_factor = 0.01,
                    autovacuum_analyze_scale_factor = 0.005
                );
            ");
        }
    }
}
