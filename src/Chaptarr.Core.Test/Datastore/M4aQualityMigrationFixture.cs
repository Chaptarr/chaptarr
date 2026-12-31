using System.Collections.Generic;
using System.Linq;
using Chaptarr.Core.Test.Common;
using Dapper;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;
using NzbDrone.Core.Profiles.Qualities;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    public class M4aQualityMigrationFixture
    {
        private const string Flat = """[{"quality":13,"items":[],"allowed":true},{"quality":10,"items":[],"allowed":true},{"quality":12,"items":[],"allowed":true},{"quality":11,"items":[],"allowed":false}]""";
        private const string M4bNotAllowed = """[{"quality":12,"items":[],"allowed":false},{"quality":10,"items":[],"allowed":true}]""";
        private const string Grouped = """[{"quality":11,"items":[],"allowed":true},{"id":1000,"name":"Lossy","items":[{"quality":10,"items":[],"allowed":true},{"quality":12,"items":[],"allowed":true}],"allowed":true}]""";
        private const string WithoutM4b = """[{"quality":10,"items":[],"allowed":true}]""";
        private const string EbookOnly = """[{"quality":3,"items":[],"allowed":true}]""";

        [TestCase(false, 1, Flat, 12, "13+ 10+ 14+ 12+ 11-", 14)]
        [TestCase(true, 1, Flat, 12, "13+ 10+ 14+ 12+ 11-", 14)]
        [TestCase(false, 1, Flat, 10, "13+ 10+ 14+ 12+ 11-", 10)]
        [TestCase(false, 1, M4bNotAllowed, 10, "14- 12- 10+", 10)]
        [TestCase(false, 1, Grouped, 1000, "11+ (10+ 14+ 12+)", 1000)]
        [TestCase(false, 1, WithoutM4b, 10, "14- 10+", 10)]
        [TestCase(false, 2, EbookOnly, 3, "3+", 3)]
        public void existing_profiles_should_rank_m4a_directly_below_m4b(bool postgres, int type, string items, int cutoff, string expectedItems, int expectedCutoff)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"INSERT INTO ""QualityProfiles"" (""Name"", ""ProfileType"", ""Cutoff"", ""Items"", ""UpgradeAllowed"", ""MinFormatScore"", ""CutoffFormatScore"", ""FormatItems"") VALUES ('existing', @type, @cutoff, @items, @upgrade, 0, 0, '[]')",
                    new { type, cutoff, items, upgrade = true });

                new MigrationController(LogManager.GetCurrentClassLogger(), null).Migrate(
                    connection.ConnectionString, new MigrationContext(MigrationType.Main, 134), database.DatabaseType);

                var profile = new QualityProfileRepository(database, null, InterfaceProxy.Proxy<ICustomFormatService>((_, _) => new List<CustomFormat>())).All().Single(p => p.Name == "existing");
                Assert.That(string.Join(" ", profile.Items.Select(Describe)), Is.EqualTo(expectedItems));
                Assert.That(profile.Cutoff, Is.EqualTo(expectedCutoff));
            }, desiredVersion: 132);
        }

        private static string Describe(QualityProfileQualityItem item) => item.Quality == null
            ? "(" + string.Join(" ", item.Items.Select(Describe)) + ")"
            : item.Quality.Id + (item.Allowed ? "+" : "-");
    }
}
