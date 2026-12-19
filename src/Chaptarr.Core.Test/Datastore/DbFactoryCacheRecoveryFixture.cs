using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Exceptions;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    public class DbFactoryCacheRecoveryFixture
    {
        private string _folder;
        private string _cachePath;
        private string _mainPath;

        [SetUp]
        public void SetUp()
        {
            _folder = Path.Combine(Path.GetTempPath(), "cache-db-recovery-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_folder);
            _cachePath = Path.Combine(_folder, "cache.db");
            _mainPath = Path.Combine(_folder, "chaptarr.db");
            File.WriteAllText(_cachePath, "old cache");
            File.WriteAllText(_cachePath + "-wal", "old wal");
            File.WriteAllText(_mainPath, "library");
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_folder, true);
        }

        [Test]
        public void failed_cache_migration_recreates_the_cache_database()
        {
            var migrations = new StubMigrationController(new InvalidOperationException("UNIQUE index over duplicate rows"));

            var db = CreateFactory(migrations).Create(MigrationType.Cache);

            Assert.That(db, Is.Not.Null);
            Assert.That(migrations.Calls, Is.EqualTo(2));
            Assert.That(File.Exists(_cachePath), Is.False, "the broken cache file is removed so the retry starts empty");
            Assert.That(File.Exists(_cachePath + "-wal"), Is.False);
            Assert.That(File.ReadAllText(_mainPath), Is.EqualTo("library"));
        }

        [Test]
        public void cache_constraint_error_from_sqlite_is_recovered()
        {
            var migrations = new StubMigrationController(new SqliteException("constraint failed", 19));

            CreateFactory(migrations).Create(MigrationType.Cache);

            Assert.That(migrations.Calls, Is.EqualTo(2));
            Assert.That(File.Exists(_cachePath), Is.False);
        }

        [TestCase(5)]
        [TestCase(8)]
        [TestCase(13)]
        public void environmental_cache_errors_still_stop_startup_and_keep_the_file(int sqliteErrorCode)
        {
            var migrations = new StubMigrationController(new SqliteException("environment", sqliteErrorCode));

            Assert.Throws<ChaptarrStartupException>(() => CreateFactory(migrations).Create(MigrationType.Cache));

            Assert.That(migrations.Calls, Is.EqualTo(1));
            Assert.That(File.ReadAllText(_cachePath), Is.EqualTo("old cache"));
        }

        [Test]
        public void cache_failure_that_repeats_after_recreating_stops_startup()
        {
            var migrations = new StubMigrationController(new InvalidOperationException("first"), new InvalidOperationException("second"));

            Assert.Throws<ChaptarrStartupException>(() => CreateFactory(migrations).Create(MigrationType.Cache));

            Assert.That(migrations.Calls, Is.EqualTo(2));
        }

        [Test]
        public void main_database_migration_failure_is_never_recovered_by_deleting_it()
        {
            var migrations = new StubMigrationController(new InvalidOperationException("bad migration"));

            Assert.Throws<ChaptarrStartupException>(() => CreateFactory(migrations).Create(MigrationType.Main));

            Assert.That(migrations.Calls, Is.EqualTo(1));
            Assert.That(File.ReadAllText(_mainPath), Is.EqualTo("library"));
        }

        [Test]
        public void log_database_migration_failure_is_not_recovered()
        {
            var migrations = new StubMigrationController(new InvalidOperationException("bad migration"));

            Assert.Throws<ChaptarrStartupException>(() => CreateFactory(migrations).Create(MigrationType.Log));

            Assert.That(migrations.Calls, Is.EqualTo(1));
        }

        private DbFactory CreateFactory(IMigrationController migrations)
        {
            var connections = new StubConnectionStringFactory(
                new DatabaseConnectionInfo(DatabaseType.SQLite, $"Data Source={_mainPath}"),
                new DatabaseConnectionInfo(DatabaseType.SQLite, $"Data Source={Path.Combine(_folder, "logs.db")}"),
                new DatabaseConnectionInfo(DatabaseType.SQLite, $"Data Source={_cachePath}"));

            return new DbFactory(migrations, connections, DispatchProxy.Create<IDiskProvider, DeletingDiskProvider>());
        }

        private sealed class StubMigrationController : IMigrationController
        {
            private readonly Queue<Exception> _failures;

            public StubMigrationController(params Exception[] failures)
            {
                _failures = new Queue<Exception>(failures);
            }

            public int Calls { get; private set; }

            public void Migrate(string connectionString, MigrationContext migrationContext, DatabaseType databaseType)
            {
                Calls++;

                if (_failures.Count > 0)
                {
                    throw _failures.Dequeue();
                }
            }
        }

        private sealed class StubConnectionStringFactory : IConnectionStringFactory
        {
            public StubConnectionStringFactory(DatabaseConnectionInfo main, DatabaseConnectionInfo log, DatabaseConnectionInfo cache)
            {
                MainDbConnection = main;
                LogDbConnection = log;
                CacheDbConnection = cache;
            }

            public DatabaseConnectionInfo MainDbConnection { get; }
            public DatabaseConnectionInfo LogDbConnection { get; }
            public DatabaseConnectionInfo CacheDbConnection { get; }

            public string GetDatabasePath(string connectionString) => new SqliteConnectionStringBuilder(connectionString).DataSource;
        }

        private class DeletingDiskProvider : DispatchProxy
        {
            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod.Name == nameof(IDiskProvider.DeleteFile))
                {
                    File.Delete((string)args[0]);
                    return null;
                }

                throw new NotImplementedException(targetMethod.Name);
            }
        }
    }
}
