using Chaptarr.Core.Test.Common;
using Dapper;
using NUnit.Framework;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    [NonParallelizable]
    public class PostgresTimestampSchemaFixture
    {
        [TestCase(MigrationType.Main)]
        [TestCase(MigrationType.Log)]
        [TestCase(MigrationType.Cache)]
        public void postgres_should_not_contain_timestamp_without_timezone_columns(MigrationType type)
        {
            // Do not pin the version: this guard also covers future migrations.
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                var columns = connection.Query<string>("""
                    SELECT table_name || '.' || column_name
                    FROM information_schema.columns
                    WHERE table_schema = current_schema() AND data_type = 'timestamp without time zone'
                    ORDER BY table_name, ordinal_position;
                    """);
                Assert.That(columns, Is.Empty, $"{type} has timestamps without time zone. Retype them to timestamptz inside IfPostgres(), as migration 130 does.");
            }, migrationType: type);
        }
    }
}
