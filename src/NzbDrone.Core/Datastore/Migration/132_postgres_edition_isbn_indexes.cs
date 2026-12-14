using Dapper;
using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    [Migration(132)]
    public class postgres_edition_isbn_indexes : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            // SQLite already has these partial indexes from the baseline schema.
            IfPostgres().Execute.WithConnection((connection, transaction) =>
            {
                foreach (var column in new[] { "Isbn10", "Isbn13" })
                {
                    connection.Execute($@"CREATE INDEX IF NOT EXISTS IX_Editions_{column}_Partial
                        ON ""Editions"" (""{column}"")
                        WHERE ""{column}"" IS NOT NULL AND LENGTH(""{column}"") > 0",
                        transaction: transaction, commandTimeout: MigrationController.CommandTimeoutSeconds);
                }
            });
        }
    }
}
