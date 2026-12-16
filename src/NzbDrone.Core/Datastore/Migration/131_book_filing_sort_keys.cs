using System;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using Dapper;
using FluentMigrator;
using NLog;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    [Migration(131)]
    public class book_filing_sort_keys : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            IfPostgres().Alter.Table("Books").AlterColumn("SortTitle").AsString(int.MaxValue).Nullable();
            Alter.Table("Editions").AddColumn("SortTitle").AsString(int.MaxValue).Nullable();
            Alter.Table("Authors").AddColumn("FilingSortName").AsString(int.MaxValue).Nullable();

            IfDatabase("SQLite").Execute.WithConnection((connection, transaction) => Backfill(connection, transaction, false));
            IfPostgres().Execute.WithConnection((connection, transaction) => Backfill(connection, transaction, true));

            // Keep the index collation and SQLite partial-index predicate aligned with the list query.
            IfDatabase("SQLite").Execute.Sql(CreateFilingIndexes("BINARY"));
            IfPostgres().Execute.Sql(CreateFilingIndexes("\"C\""));
            IfDatabase("SQLite").Execute.Sql(@"CREATE INDEX ""IX_Editions_BookId_SelectedFilingTitle"" ON ""Editions"" (""BookId"", ""SortTitle"") WHERE ""Monitored"" = TRUE;");
            Execute.Sql(@"DROP INDEX IF EXISTS ""IX_Books_MediaType_TitleSort"";");

            // Existing SQLite statistics otherwise favor the old, non-covering edition lookup.
            // Analyze only the new lookup index; leave every other index's statistics alone.
            IfDatabase("SQLite").Execute.WithConnection((connection, transaction) =>
                connection.Execute(@"ANALYZE ""IX_Editions_BookId_SelectedFilingTitle"";", transaction: transaction,
                    commandTimeout: MigrationController.CommandTimeoutSeconds));
        }

        private static string CreateFilingIndexes(string collation) => $@"
            CREATE INDEX ""IX_Books_MediaType_FilingTitle_Id"" ON ""Books"" (""MediaType"", ""SortTitle"" COLLATE {collation}, ""Id"");
            CREATE INDEX ""IX_Editions_SelectedFilingTitle_BookId"" ON ""Editions"" (""Monitored"", ""SortTitle"" COLLATE {collation}, ""BookId"") WHERE ""Monitored"" = TRUE AND ""SortTitle"" IS NOT NULL;";

        private sealed class TitleRow
        {
            public int Id { get; set; }
            public string Title { get; set; }
        }

        internal static void Backfill(IDbConnection connection, IDbTransaction transaction, bool postgres)
        {
            foreach (var (table, source, key) in new[] { ("Books", "Title", "SortTitle"), ("Editions", "Title", "SortTitle"), ("Authors", "SortNameLastFirst", "FilingSortName") })
            {
                const int batchSize = 4096;
                var timer = Stopwatch.StartNew();
                var logger = LogManager.GetCurrentClassLogger();
                long afterId = long.MinValue;
                long scanned = 0;
                long changed = 0;
                var batches = 0;
                while (true)
                {
                    var rows = connection.Query<TitleRow>($@"SELECT ""Id"", ""{source}"" AS ""Title"" FROM ""{table}""
                        WHERE ""Id"" > @afterId ORDER BY ""Id"" LIMIT @batchSize", new { afterId, batchSize },
                        transaction, commandTimeout: MigrationController.CommandTimeoutSeconds).ToArray();
                    if (rows.Length == 0) break;
                    var ids = rows.Select(row => row.Id).ToArray();
                    var keys = rows.Select(row => table == "Editions" && row.Title == null ? null : BookTitleDisplay.GetFilingTitle(row.Title)).ToArray();
                    var sourceRows = postgres
                        ? "(SELECT (value->>0)::int AS id, value->>1 AS key FROM jsonb_array_elements(CAST(@rows AS jsonb))) AS v"
                        : "(SELECT json_extract(value, '$[0]') AS id, json_extract(value, '$[1]') AS key FROM json_each(@rows)) AS v";
                    var distinct = postgres ? "IS DISTINCT FROM" : "IS NOT";
                    changed += connection.Execute($@"UPDATE ""{table}"" SET ""{key}"" = v.key FROM {sourceRows}
                        WHERE ""{table}"".""Id"" = v.id AND ""{table}"".""{key}"" {distinct} v.key",
                        new { rows = JsonSerializer.Serialize(ids.Select((id, index) => new object[] { id, keys[index] })) },
                        transaction, commandTimeout: MigrationController.CommandTimeoutSeconds);
                    afterId = ids[^1];
                    scanned += ids.Length;
                    batches++;
                    if (batches % 100 == 0)
                        logger.Info("Filing keys {0}: scanned {1}, changed {2}, elapsed {3} ms", table, scanned, changed, timer.ElapsedMilliseconds);
                    if (rows.Length < batchSize) break;
                }

                logger.Info("Filing keys {0}: scanned {1}, changed {2}, batches {3}, elapsed {4} ms", table, scanned, changed, batches, timer.ElapsedMilliseconds);
            }
        }
    }
}
