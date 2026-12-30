using Npgsql;
using NUnit.Framework;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    public class ConnectionStringFactoryFixture
    {
        [Test]
        public void postgres_connections_skip_the_pool_reset()
        {
            var config = Proxy<IConfigFileProvider>((method, _) => method.Name switch
            {
                "get_PostgresHost" => "postgres.local",
                "get_PostgresPort" => 5432,
                "get_PostgresUser" => "chaptarr",
                "get_PostgresPassword" => "secret",
                "get_PostgresMainDb" => "chaptarr-main",
                "get_PostgresLogDb" => "chaptarr-log",
                "get_PostgresCacheDb" => "chaptarr-cache",
                _ => method.ReturnType.IsValueType ? System.Activator.CreateInstance(method.ReturnType) : null
            });

            var factory = new ConnectionStringFactory(Proxy<IAppFolderInfo>((_, _) => null), config);

            foreach (var connection in new[] { factory.MainDbConnection, factory.LogDbConnection, factory.CacheDbConnection })
            {
                var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);

                Assert.That(connection.DatabaseType, Is.EqualTo(DatabaseType.PostgreSQL));
                Assert.That(builder.NoResetOnClose, Is.True);
                Assert.That(builder.Pooling, Is.True, "app connections stay pooled");
            }
        }
    }
}
