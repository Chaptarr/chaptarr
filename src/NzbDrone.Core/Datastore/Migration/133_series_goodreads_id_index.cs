using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    [Migration(133)]
    public class series_goodreads_id_index : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            // The unique index covers original series only, so looking up the narrator
            // variants of one series scanned every row of SeriesBookLink.
            Create.Index("IX_Series_GoodreadsSeriesId").OnTable("Series").OnColumn("GoodreadsSeriesId");
        }
    }
}
