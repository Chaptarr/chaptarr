using System.Data;
using System.Linq;
using System.Text.Json.Nodes;
using Dapper;
using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    [Migration(134)]
    public class add_m4a_quality : NzbDroneMigrationBase
    {
        private const int M4bId = 12;
        private const int M4aId = 14;
        private const int AudiobookProfileType = 1;

        protected override void MainDbUpgrade()
        {
            Execute.WithConnection(AddM4aToProfiles);
        }

        private static void AddM4aToProfiles(IDbConnection connection, IDbTransaction transaction)
        {
            var profiles = connection.Query<ProfileRow>(@"SELECT ""Id"", ""ProfileType"", ""Cutoff"", ""Items"" FROM ""QualityProfiles""",
                transaction: transaction, commandTimeout: MigrationController.CommandTimeoutSeconds).ToList();

            foreach (var profile in profiles)
            {
                if (!AddM4a(profile))
                {
                    continue;
                }

                connection.Execute(@"UPDATE ""QualityProfiles"" SET ""Items"" = @Items, ""Cutoff"" = @Cutoff WHERE ""Id"" = @Id",
                    profile, transaction, commandTimeout: MigrationController.CommandTimeoutSeconds);
            }
        }

        private static bool AddM4a(ProfileRow profile)
        {
            var options = new JsonNodeOptions { PropertyNameCaseInsensitive = true };

            if (JsonNode.Parse(profile.Items, options) is not JsonArray items || Find(items, M4aId).List != null)
            {
                return false;
            }

            // Items are stored worst to best. M4A goes directly below M4B and is allowed wherever M4B is.
            var (list, index) = Find(items, M4bId);

            if (list != null)
            {
                list.Insert(index, CreateItem(list[index]["allowed"]?.GetValue<bool>() == true));

                // The two are the same format, so an M4A already satisfies a profile that stops at M4B.
                if (profile.Cutoff == M4bId)
                {
                    profile.Cutoff = M4aId;
                }
            }
            else if (profile.ProfileType == AudiobookProfileType && items.Count > 0)
            {
                items.Insert(0, CreateItem(false));
            }
            else
            {
                return false;
            }

            profile.Items = items.ToJsonString();
            return true;
        }

        private static (JsonArray List, int Index) Find(JsonArray items, int qualityId)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i]?["quality"]?.GetValue<int>() == qualityId)
                {
                    return (items, i);
                }

                if (items[i]?["items"] is JsonArray children)
                {
                    var match = Find(children, qualityId);

                    if (match.List != null)
                    {
                        return match;
                    }
                }
            }

            return (null, -1);
        }

        private static JsonObject CreateItem(bool allowed)
        {
            return new JsonObject
            {
                ["quality"] = M4aId,
                ["items"] = new JsonArray(),
                ["allowed"] = allowed
            };
        }

        private sealed class ProfileRow
        {
            public int Id { get; set; }
            public int ProfileType { get; set; }
            public int Cutoff { get; set; }
            public string Items { get; set; }
        }
    }
}
