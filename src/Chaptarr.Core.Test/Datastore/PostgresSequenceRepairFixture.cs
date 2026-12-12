using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chaptarr.Core.Test.Common;
using Dapper;
using NLog;
using NLog.Config;
using NLog.Targets;
using Npgsql;
using NUnit.Framework;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace Chaptarr.Core.Test.Datastore
{
    [TestFixture]
    [NonParallelizable]
    public class PostgresSequenceRepairFixture
    {
        private static readonly Logger Logger = LogManager.GetLogger(nameof(PostgresSequenceRepairFixture));

        private static void Repair(IDbConnection connection) => PostgresSequenceRepair.Run(connection.ConnectionString, Logger);

        private static string[] RepairWarnings(IDbConnection connection)
        {
            var target = new MemoryTarget { Layout = "${message}" };
            using var factory = new LogFactory();
            var config = new LoggingConfiguration(factory);
            config.AddRule(LogLevel.Warn, LogLevel.Fatal, target);
            factory.Configuration = config;
            PostgresSequenceRepair.Run(connection.ConnectionString, factory.GetLogger("CounterFixture"));
            return target.Logs.ToArray();
        }

        private sealed class CaptureTarget : Target
        {
            public List<LogEventInfo> Events { get; } = new();
            public Action<LogEventInfo> OnWrite { get; init; }

            protected override void Write(LogEventInfo logEvent)
            {
                Events.Add(logEvent);
                OnWrite?.Invoke(logEvent);
            }
        }

        private static LogEventInfo[] Capture(Action action, Action<LogEventInfo> onWrite = null)
        {
            using var target = new CaptureTarget { OnWrite = onWrite };
            var previous = LogManager.Configuration;
            var config = previous ?? new LoggingConfiguration();
            var rule = new LoggingRule("*", LogLevel.Debug, target);
            config.LoggingRules.Insert(0, rule);
            LogManager.Configuration = config;
            try
            {
                action();
                return target.Events.ToArray();
            }
            finally
            {
                config.LoggingRules.Remove(rule);
                LogManager.Configuration = previous;
                LogManager.ReconfigExistingLoggers();
            }
        }

        private static void Startup(string connectionString, MigrationType type = MigrationType.Main, bool postgres = true, long? version = null)
        {
            var info = new DatabaseConnectionInfo(postgres ? DatabaseType.PostgreSQL : DatabaseType.SQLite, connectionString);
            var factory = new DbFactory(new MigrationController(Logger, null),
                InterfaceProxy.Proxy<IConnectionStringFactory>((_, _) => info), null);
            Assert.That(factory.Create(new MigrationContext(type, version)), Is.Not.Null);
        }

        private static void InsertRepairPeers(IDbConnection connection)
        {
            connection.Execute(@"INSERT INTO ""Config"" (""Id"", ""Key"", ""Value"") OVERRIDING SYSTEM VALUE VALUES (10000, 'counterfixture', 'retained');
                INSERT INTO ""Tags"" (""Id"", ""Label"") OVERRIDING SYSTEM VALUE VALUES (10000, 'counterfixture')");
            SetCounter(connection, "Config", 1, false);
            SetCounter(connection, "Tags", 1, false);
        }

        private static void AssertError(LogEventInfo[] logs, string table, string state)
        {
            var errors = logs.Where(e => e.Level == LogLevel.Error).ToArray();
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0].FormattedMessage, Is.EqualTo(
                $"PostgreSQL ID counter repair failed for public.\"{table}\" (SQLSTATE {state}); left unchanged; retried at next start. Startup will continue."));
        }

        private static void AssertPeersRepaired(IDbConnection connection)
        {
            Assert.That(State(connection, "Config"), Is.EqualTo("10001:false"));
            Assert.That(State(connection, "Tags"), Is.EqualTo("10001:false"));
        }

        private static string Sequence(IDbConnection connection, string table) =>
            connection.ExecuteScalar<string>("SELECT pg_get_serial_sequence(@table, 'Id')", new { table = $"\"{table}\"" });

        private static string State(IDbConnection connection, string table) =>
            connection.ExecuteScalar<string>($"SELECT last_value::text || ':' || is_called::text FROM {Sequence(connection, table)}");

        private static void SetCounter(IDbConnection connection, string table, long value, bool called) =>
            connection.Execute("SELECT setval(@sequence::regclass, @value, @called)", new { sequence = Sequence(connection, table), value, called });

        private static void InsertTask(IDbConnection connection, int id) => connection.Execute(@"
            INSERT INTO ""ScheduledTasks"" (""Id"", ""TypeName"", ""Interval"", ""LastExecution"", ""LastStartTime"")
            OVERRIDING SYSTEM VALUE VALUES (@id, 'Counter fixture', 1, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)", new { id });

        private static int InsertTask(IDbConnection connection) => connection.ExecuteScalar<int>(@"
            INSERT INTO ""ScheduledTasks"" (""TypeName"", ""Interval"", ""LastExecution"", ""LastStartTime"")
            VALUES ('New counter fixture', 1, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP) RETURNING ""Id""");

        [TestCase(1, false)]
        [TestCase(100, false)]
        [TestCase(99, true)]
        public void startup_repairs_behind_or_uncalled_equal_counter_without_changing_rows(long last, bool called)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                InsertTask(connection, 1);
                InsertTask(connection, 100);
                SetCounter(connection, "ScheduledTasks", last, called);
                var before = connection.Query<string>("SELECT row_to_json(t)::text FROM \"ScheduledTasks\" t ORDER BY \"Id\"").ToArray();
                Startup(connection.ConnectionString);
                Assert.That(connection.Query<string>("SELECT row_to_json(t)::text FROM \"ScheduledTasks\" t ORDER BY \"Id\""), Is.EqualTo(before));
                Assert.That(InsertTask(connection), Is.EqualTo(101));
            });
        }

        [Test]
        public void released_postgres_schema_with_a_behind_alias_counter_upgrades_through_migration_111()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"INSERT INTO ""Authors"" (""Id"", ""Name"", ""CleanName"", ""Path"", ""Monitored"", ""Added"")
                    OVERRIDING SYSTEM VALUE VALUES (100, 'Counter Author', 'counter author', '/fixture', true, CURRENT_TIMESTAMP);
                    INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""AnyEditionOk"", ""Added"")
                    OVERRIDING SYSTEM VALUE VALUES (200, 100, 'Counter Book', 'counter book', 0, true, CURRENT_TIMESTAMP);
                    INSERT INTO ""Editions"" (""Id"", ""BookId"", ""Title"", ""Monitored"", ""Asin"")
                    OVERRIDING SYSTEM VALUE VALUES (300, 200, 'Counter Edition', true, 'B000000002');
                    INSERT INTO ""ProviderAliasIndex"" (""Id"", ""EntityType"", ""EntityId"", ""Scope"", ""Provider"", ""NormalizedProviderId"", ""CreatedAt"", ""UpdatedAt"")
                    OVERRIDING SYSTEM VALUE VALUES (1, 'Edition', 300, 'edition', 'az', 'B000000001', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);");
                SetCounter(connection, "ProviderAliasIndex", 1, false);
                // With this planner setting the old literal 'Id' inventory fails on VersionInfo.
                var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString) { Options = "-c enable_nestloop=off" };

                Startup(config.ConnectionString, version: 111);

                Assert.That(connection.ExecuteScalar<long>("SELECT MAX(\"Version\") FROM \"VersionInfo\""), Is.EqualTo(111));
                Assert.That(connection.ExecuteScalar<int>(@"SELECT ""Id"" FROM ""ProviderAliasIndex"" WHERE ""NormalizedProviderId"" = 'B000000001'"), Is.EqualTo(1));
                Assert.That(connection.ExecuteScalar<int>(@"SELECT ""Id"" FROM ""ProviderAliasIndex"" WHERE ""NormalizedProviderId"" = 'B000000002'"), Is.GreaterThan(1));
            }, desiredVersion: 107);
        }

        [TestCase(false, MigrationType.Log)]
        [TestCase(true, MigrationType.Log)]
        [TestCase(false, MigrationType.Cache)]
        [TestCase(true, MigrationType.Cache)]
        public void log_and_cache_startup_preserve_rows_and_allow_the_next_insert(bool postgres, MigrationType type)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                using var connection = database.OpenConnection();
                var table = type == MigrationType.Log ? "Logs" : "HttpResponse";
                var columns = type == MigrationType.Log ? "\"Message\",\"Time\",\"Logger\",\"Level\""
                    : "\"Url\",\"LastRefresh\",\"Expiry\",\"Value\",\"StatusCode\"";
                var values = type == MigrationType.Log ? "'retained',CURRENT_TIMESTAMP,'CounterFixture','Warn'"
                    : "'https://counter.invalid/',CURRENT_TIMESTAMP,CURRENT_TIMESTAMP,'retained',200";
                var identity = postgres ? "OVERRIDING SYSTEM VALUE" : string.Empty;
                connection.Execute($"INSERT INTO \"{table}\" (\"Id\",{columns}) {identity} VALUES (100,{values})");
                if (postgres) SetCounter(connection, table, 1, false);
                Startup(connection.ConnectionString, type, postgres);
                Assert.That(connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM \"{table}\""), Is.EqualTo(1));
                var valueColumn = type == MigrationType.Log ? "Message" : "Value";
                Assert.That(connection.ExecuteScalar<string>($"SELECT \"{valueColumn}\" FROM \"{table}\" WHERE \"Id\"=100"), Is.EqualTo("retained"));
                if (postgres) Assert.That(State(connection, table), Is.EqualTo("101:false"));
                // HttpResponse.Url is unique (one cached response per URL), so the next row needs its own URL.
                var nextValues = values.Replace("https://counter.invalid/", "https://counter.invalid/next");
                Assert.That(connection.ExecuteScalar<int>($"INSERT INTO \"{table}\" ({columns}) VALUES ({nextValues}) RETURNING \"Id\""), Is.EqualTo(101));
            }, migrationType: type);
        }

        [TestCase(100, true)]
        [TestCase(200, false)]
        [TestCase(200, true)]
        public void healthy_or_ahead_counters_and_repeated_startup_are_exact_no_ops(long last, bool called)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                InsertTask(connection, 100);
                SetCounter(connection, "ScheduledTasks", last, called);
                var state = State(connection, "ScheduledTasks");
                var filenode = connection.ExecuteScalar<long>("SELECT pg_relation_filenode(@sequence::regclass)::bigint", new { sequence = Sequence(connection, "ScheduledTasks") });
                Repair(connection);
                Repair(connection);
                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(state));
                Assert.That(connection.ExecuteScalar<long>("SELECT pg_relation_filenode(@sequence::regclass)::bigint", new { sequence = Sequence(connection, "ScheduledTasks") }), Is.EqualTo(filenode));
            });
        }

        [Test]
        public void healthy_startup_succeeds_with_writes_forbidden_and_preserves_every_sequence()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                InsertTask(connection);
                var sequences = connection.Query<string>("SELECT format('%I.%I', schemaname, sequencename) FROM pg_sequences WHERE schemaname = current_schema() ORDER BY sequencename").ToArray();
                string[] ReadStates() => sequences.Select(sequence => connection.ExecuteScalar<string>(
                    $"SELECT last_value::text || ':' || is_called::text FROM {sequence}")).ToArray();
                var before = ReadStates();
                var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString) { Options = "-c default_transaction_read_only=on" };
                using var readOnly = new NpgsqlConnection(config.ConnectionString);
                readOnly.Open();
                Assert.That(readOnly.ExecuteScalar<string>("SHOW transaction_read_only"), Is.EqualTo("on"));

                var logs = Capture(() => Startup(config.ConnectionString));

                Assert.That(logs.Where(e => e.Level >= LogLevel.Warn), Is.Empty);
                Assert.That(logs.Any(e => e.FormattedMessage.StartsWith("PostgreSQL ID counter public.\"ScheduledTasks\":", StringComparison.Ordinal)), Is.True);
                Assert.That(ReadStates(), Is.EqualTo(before));

                SetCounter(connection, "ScheduledTasks", 1, false);
                before = ReadStates();
                logs = Capture(() => Startup(config.ConnectionString));
                AssertError(logs, "ScheduledTasks", PostgresErrorCodes.ReadOnlySqlTransaction);
                Assert.That(ReadStates(), Is.EqualTo(before));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void whole_pass_budget_cancels_active_sql_and_reports_remaining_tables(bool duringRepair)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                if (duringRepair)
                {
                    InsertTask(connection, 100);
                    SetCounter(connection, "ScheduledTasks", 1, false);
                }

                // The table read or sequence repair could otherwise wait two seconds.
                using (var locker = connection.BeginTransaction())
                {
                    if (duringRepair)
                    {
                        connection.ExecuteScalar<long>("SELECT nextval(@sequence::regclass)",
                            new { sequence = Sequence(connection, "ScheduledTasks") }, locker);
                    }
                    else
                    {
                        connection.Execute("LOCK TABLE \"ScheduledTasks\" IN ACCESS EXCLUSIVE MODE", transaction: locker);
                    }

                    var logs = Capture(() => ExpireAfterCounterBlocks((NpgsqlConnection)connection, locker, duringRepair).GetAwaiter().GetResult());
                    var error = logs.Single(e => e.Level == LogLevel.Error);
                    Assert.That(error.FormattedMessage, Does.Contain("ScheduledTasks"));
                    Assert.That(error.Exception, Is.InstanceOf<OperationCanceledException>());
                    if (!duringRepair)
                    {
                        var processed = logs.Count(e => e.FormattedMessage.StartsWith("PostgreSQL ID counter public.", StringComparison.Ordinal));
                        var summary = logs.Single(e => e.FormattedMessage.StartsWith("PostgreSQL ID counter check finished:", StringComparison.Ordinal));
                        Assert.That(summary.Parameters[1], Is.EqualTo(processed), "The interrupted individual read must not count as checked.");
                    }

                    Assert.That(logs.Any(e => e.Level == LogLevel.Warn &&
                        e.FormattedMessage.Contains("Unchecked counters will be checked at next start.", StringComparison.Ordinal)), Is.True);
                    Assert.That(logs.Count(e => e.Level == LogLevel.Info &&
                        e.FormattedMessage.StartsWith("PostgreSQL ID counter check finished:", StringComparison.Ordinal)), Is.EqualTo(1));
                    if (duringRepair)
                    {
                        using var writable = database.OpenConnection();
                        using var writer = writable.BeginTransaction();
                        writable.Execute("LOCK TABLE \"ScheduledTasks\" IN ROW EXCLUSIVE MODE NOWAIT", transaction: writer);
                        Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo("1:true"));
                    }
                }

                if (duringRepair)
                {
                    Startup(connection.ConnectionString);
                    Assert.That(InsertTask(connection), Is.EqualTo(101));
                }
            });
        }

        private static async Task ExpireAfterCounterBlocks(NpgsqlConnection blocker, IDbTransaction locker, bool duringRepair)
        {
            var expectedBudget = TimeSpan.FromSeconds(30);
            var clock = new TestDeadline();
            var config = new NpgsqlConnectionStringBuilder(blocker.ConnectionString) { ApplicationName = "counter-test-" + Guid.NewGuid().ToString("N") };
            using var observer = new NpgsqlConnection(blocker.ConnectionString);
            using var watchdog = new CancellationTokenSource(TestDeadline.Watchdog);
            await observer.OpenAsync(watchdog.Token);
            // The pass budget must be the cancellation source. Otherwise the normal 2 s
            // lock timeout can win before a busy runner observes the blocked statement.
            var run = Task.Run(() => PostgresSequenceRepair.Run(config.ConnectionString, Logger, expectedBudget, clock, lockTimeoutMilliseconds: 0));
            try
            {
                // Do not confuse the short optimistic prefetch with the individual table read.
                var observe = new CommandDefinition(@"
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_activity
                        WHERE application_name = @App AND @Blocker = ANY(pg_blocking_pids(pid))
                          AND CASE WHEN @Repair THEN query LIKE '%ALTER SEQUENCE%NO CYCLE%'
                                   ELSE query ~ '^[[:space:]]*SELECT' AND query LIKE '%ScheduledTasks%'
                                        AND query NOT LIKE '%UNION ALL%' END)",
                    new { App = config.ApplicationName, Blocker = blocker.ProcessID, Repair = duringRepair },
                    cancellationToken: watchdog.Token);
                while (!await observer.ExecuteScalarAsync<bool>(observe))
                {
                    Assert.That(run.IsCompleted, Is.False, "The counter pass finished before the target SQL was blocked.");
                    await Task.Delay(25, watchdog.Token);
                }
                await clock.Expire(expectedBudget);
                await run.WaitAsync(watchdog.Token);
            }
            finally
            {
                if (!run.IsCompleted)
                {
                    locker.Rollback();
                    await run.WaitAsync(TestDeadline.Watchdog);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void broken_connection_warns_how_many_tables_were_not_checked(bool duringPrefetch)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"CREATE SCHEMA counter_disconnect;
                    CREATE TABLE counter_disconnect.""A"" (""Id"" int GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    CREATE TABLE counter_disconnect.""B"" (""Id"" int GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    CREATE TABLE counter_disconnect.""C"" (""Id"" int GENERATED ALWAYS AS IDENTITY PRIMARY KEY);");
                var name = "counter_disconnect_" + Guid.NewGuid().ToString("N");
                var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString)
                {
                    ApplicationName = name,
                    SearchPath = "counter_disconnect"
                };
                var terminated = false;
                var logs = Capture(() => PostgresSequenceRepair.Run(config.ConnectionString, Logger), log =>
                {
                    var inventoried = log.FormattedMessage.StartsWith("PostgreSQL ID counter inventory:", StringComparison.Ordinal);
                    if (!duringPrefetch && inventoried)
                    {
                        // Make the combined read fail promptly so the next check uses fallback.
                        connection.Execute(@"DROP TABLE counter_disconnect.""C""");
                    }

                    var checkedFirst = log.FormattedMessage.StartsWith("PostgreSQL ID counter counter_disconnect.\"A\":", StringComparison.Ordinal);
                    if (!terminated && (duringPrefetch ? inventoried : checkedFirst))
                    {
                        terminated = connection.ExecuteScalar<bool>("SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE application_name = @Name", new { Name = name });
                    }
                });

                Assert.That(terminated, Is.True);
                var error = logs.Single(e => e.Level == LogLevel.Error);
                Assert.That(error.FormattedMessage, Does.StartWith(duringPrefetch
                    ? "PostgreSQL ID counter prefetch stopped"
                    : "PostgreSQL ID counter repair failed for counter_disconnect.\"B\""));
                var processed = duringPrefetch ? 0 : 1;
                Assert.That(logs.Single(e => e.Level == LogLevel.Warn).FormattedMessage, Is.EqualTo(
                    $"PostgreSQL ID counter pass stopped: {processed} of 3 tables processed; {3 - processed} not checked. Unchecked counters will be checked at next start."));
                var summary = logs.Single(e => e.FormattedMessage.StartsWith("PostgreSQL ID counter check finished:", StringComparison.Ordinal));
                Assert.That(summary.Parameters.Take(5), Is.EqualTo(new[] { 3, processed, 0, 0, 1 }));
            });
        }

        [Test]
        public void empty_unused_counters_are_not_advanced()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                var state = State(connection, "ScheduledTasks");
                Repair(connection);
                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(state));
                Assert.That(InsertTask(connection), Is.EqualTo(1));
            });
        }

        [Test]
        public void custom_cached_allocation_is_not_misidentified_as_safe_from_its_high_water_mark()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                var sequence = Sequence(connection, "ScheduledTasks");
                connection.Execute($"ALTER SEQUENCE {sequence} CACHE 20");
                using var cached = database.OpenConnection();
                Assert.That(InsertTask(cached), Is.EqualTo(1));
                InsertTask(connection, 2);
                InsertTask(connection, 15);
                var state = State(connection, "ScheduledTasks");
                Assert.That(state, Is.EqualTo("20:true"), "Reserved high-water mark is above every stored Id, but this session still holds Id 2.");
                Assert.That(RepairWarnings(connection), Has.Some.Contains("Skipped automatic PostgreSQL ID counter check for public.\"ScheduledTasks\""));
                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(state));
                Assert.That(connection.ExecuteScalar<long>("SELECT seqcache FROM pg_sequence WHERE seqrelid=@sequence::regclass", new { sequence }), Is.EqualTo(20));
                Assert.That(Assert.Throws<PostgresException>(() => InsertTask(cached)).SqlState, Is.EqualTo(PostgresErrorCodes.UniqueViolation), "Skipping is explicitly not a claim that custom cached allocations were repaired.");
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void repair_session_keeps_its_timeouts_after_prefetch(bool blockRead)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                if (!connection.ExecuteScalar<bool>("SELECT rolsuper FROM pg_roles WHERE rolname = current_user"))
                {
                    Assert.Ignore("Recording the repair session settings requires a PostgreSQL test superuser.");
                }

                connection.Execute(@"CREATE SCHEMA counter_limits;
                    CREATE TABLE counter_limits.""Repair"" (""Id"" int GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    INSERT INTO counter_limits.""Repair"" OVERRIDING SYSTEM VALUE VALUES (100);
                    CREATE TABLE counter_limits.observed_settings (lock_wait text, idle_limit text);
                    CREATE FUNCTION counter_limits.record_settings() RETURNS event_trigger LANGUAGE plpgsql AS $$
                    BEGIN
                        INSERT INTO counter_limits.observed_settings VALUES
                            (current_setting('lock_timeout'), current_setting('idle_in_transaction_session_timeout'));
                    END;
                    $$;
                    CREATE EVENT TRIGGER counter_repair_settings ON ddl_command_start
                        WHEN TAG IN ('ALTER SEQUENCE') EXECUTE FUNCTION counter_limits.record_settings()");

                var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString)
                {
                    SearchPath = "counter_limits",
                    Options = "-c lock_timeout=1s -c idle_in_transaction_session_timeout=45s"
                };
                using (var locker = blockRead ? connection.BeginTransaction() : null)
                {
                    if (blockRead)
                    {
                        connection.Execute(@"LOCK TABLE counter_limits.""Repair"" IN ACCESS EXCLUSIVE MODE", transaction: locker);
                    }

                    var released = false;
                    var logs = Capture(() => PostgresSequenceRepair.Run(config.ConnectionString, Logger), log =>
                    {
                        if (blockRead && log.FormattedMessage.StartsWith("PostgreSQL ID counter prefetch failed;", StringComparison.Ordinal))
                        {
                            locker.Rollback(); // The prefetch hit its limit; let fallback repair the row.
                            released = true;
                        }
                    });

                    Assert.That(released, Is.EqualTo(blockRead));
                    Assert.That(logs.Where(e => e.Level == LogLevel.Error), Is.Empty);
                    if (!blockRead)
                    {
                        Assert.That(logs.Any(e => e.FormattedMessage.StartsWith("PostgreSQL ID counter prefetch:", StringComparison.Ordinal)), Is.True);
                    }
                }

                var settings = connection.Query<string>("SELECT DISTINCT lock_wait || '|' || idle_limit FROM counter_limits.observed_settings");
                Assert.That(settings, Is.EqualTo(new[] { "2s|20s" }));
                Assert.That(connection.ExecuteScalar<int>(@"INSERT INTO counter_limits.""Repair"" DEFAULT VALUES RETURNING ""Id"""), Is.EqualTo(101));
            });
        }

        [Test]
        public void combined_read_falls_back_after_one_table_lock()
        {
            VerifyCombinedRead(blockRead: true, unsupported: false);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void combined_read_repairs_supported_peers_without_modifying_unused_or_unsupported_counters(bool unsupported)
        {
            VerifyCombinedRead(blockRead: false, unsupported);
        }

        private static void VerifyCombinedRead(bool blockRead, bool unsupported)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"CREATE SCHEMA counter_prefetch;
                    CREATE TABLE counter_prefetch.""ARead"" (""Id"" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    CREATE TABLE counter_prefetch.""BBlocked"" (""Id"" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    CREATE TABLE counter_prefetch.""CRepair"" (""Id"" smallint GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    CREATE TABLE counter_prefetch.""DEmpty"" (""Id"" integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    INSERT INTO counter_prefetch.""ARead"" OVERRIDING SYSTEM VALUE VALUES (4000000000);
                    INSERT INTO counter_prefetch.""BBlocked"" OVERRIDING SYSTEM VALUE VALUES (100);
                    INSERT INTO counter_prefetch.""CRepair"" OVERRIDING SYSTEM VALUE VALUES (100)");
                if (unsupported)
                {
                    connection.Execute(@"ALTER SEQUENCE counter_prefetch.""BBlocked_Id_seq"" CACHE 20");
                }

                var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString) { SearchPath = "counter_prefetch" };
                using (var locker = connection.BeginTransaction())
                {
                    if (blockRead)
                    {
                        connection.Execute(@"LOCK TABLE counter_prefetch.""BBlocked"" IN ACCESS EXCLUSIVE MODE", transaction: locker);
                    }

                    var lockedAfterPrefetch = false;
                    var logs = Capture(() => PostgresSequenceRepair.Run(config.ConnectionString, Logger), log =>
                    {
                        if (!blockRead && log.FormattedMessage.StartsWith("PostgreSQL ID counter prefetch:", StringComparison.Ordinal))
                        {
                            // A second read of this healthy table would now fail.
                            connection.Execute(@"LOCK TABLE counter_prefetch.""DEmpty"" IN ACCESS EXCLUSIVE MODE NOWAIT", transaction: locker);
                            lockedAfterPrefetch = true;
                        }
                    });
                    var errors = logs.Where(e => e.Level == LogLevel.Error).ToArray();
                    if (blockRead)
                    {
                        Assert.That(errors, Has.Length.EqualTo(1));
                        Assert.That(errors[0].FormattedMessage, Does.Contain("counter_prefetch.\"BBlocked\""));
                        Assert.That(((PostgresException)errors[0].Exception).SqlState, Is.EqualTo(PostgresErrorCodes.LockNotAvailable));
                        Assert.That(logs.Single(e => e.FormattedMessage.StartsWith("PostgreSQL ID counter prefetch failed", StringComparison.Ordinal)).Exception,
                            Is.TypeOf<PostgresException>().With.Property(nameof(PostgresException.SqlState)).EqualTo(PostgresErrorCodes.LockNotAvailable));
                    }
                    else
                    {
                        Assert.That(lockedAfterPrefetch, Is.True);
                        Assert.That(errors, Is.Empty);
                        var read = logs.Single(e => e.FormattedMessage.StartsWith("PostgreSQL ID counter prefetch:", StringComparison.Ordinal));
                        Assert.That(read.Parameters[0], Is.EqualTo(unsupported ? 3 : 4));
                    }

                    if (unsupported)
                    {
                        Assert.That(logs.Any(e => e.Level == LogLevel.Warn &&
                            e.FormattedMessage.StartsWith("Skipped automatic PostgreSQL ID counter check for counter_prefetch.\"BBlocked\"", StringComparison.Ordinal)), Is.True);
                    }
                }

                Assert.That(connection.ExecuteScalar<long>(@"INSERT INTO counter_prefetch.""ARead"" DEFAULT VALUES RETURNING ""Id"""), Is.EqualTo(4_000_000_001L));
                Assert.That(connection.ExecuteScalar<bool>(@"SELECT is_called FROM counter_prefetch.""DEmpty_Id_seq"""), Is.False);
                Assert.That(connection.ExecuteScalar<int>(@"INSERT INTO counter_prefetch.""CRepair"" DEFAULT VALUES RETURNING ""Id"""), Is.EqualTo(101));
                Assert.That(connection.ExecuteScalar<long>(@"SELECT last_value FROM counter_prefetch.""BBlocked_Id_seq"""), Is.EqualTo(blockRead || unsupported ? 1 : 101));
            });
        }

        [Test]
        public void table_lock_timeout_is_nonfatal_and_other_tables_still_repair()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                InsertRepairPeers(connection);
                InsertTask(connection, 100);
                var before = State(connection, "ScheduledTasks");
                using (var writer = connection.BeginTransaction())
                {
                    connection.Execute("UPDATE \"ScheduledTasks\" SET \"Interval\" = 2", transaction: writer);
                    var logs = Capture(() => Startup(connection.ConnectionString));
                    AssertError(logs, "ScheduledTasks", PostgresErrorCodes.LockNotAvailable);
                    Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(before));
                    AssertPeersRepaired(connection);
                    writer.Rollback();
                }

                Startup(connection.ConnectionString);
                Assert.That(InsertTask(connection), Is.EqualTo(101));
            });
        }

        [Test]
        public void direct_sequence_allocation_blocks_only_its_table_repair()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                InsertRepairPeers(connection);
                InsertTask(connection, 100);
                using var allocator = connection.BeginTransaction();
                connection.ExecuteScalar<long>("SELECT nextval(@sequence::regclass)", new { sequence = Sequence(connection, "ScheduledTasks") }, allocator);
                var before = State(connection, "ScheduledTasks");
                var logs = Capture(() => Startup(connection.ConnectionString));
                AssertError(logs, "ScheduledTasks", PostgresErrorCodes.LockNotAvailable);
                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(before));
                AssertPeersRepaired(connection);
                allocator.Rollback();
                Startup(connection.ConnectionString);
                Assert.That(InsertTask(connection), Is.EqualTo(101));
            });
        }

        [Test]
        public void writer_advancing_counter_after_initial_read_is_not_rewound()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                InsertTask(connection, 100);
                using var read = new ManualResetEventSlim();
                using var resume = new ManualResetEventSlim();
                var repair = Task.Run(() => Capture(() => Startup(connection.ConnectionString), log =>
                {
                    if (log.FormattedMessage.StartsWith("PostgreSQL ID counter public.\"ScheduledTasks\":", StringComparison.Ordinal))
                    {
                        read.Set();
                        Assert.That(resume.Wait(TimeSpan.FromSeconds(30)), Is.True);
                    }
                }));
                try
                {
                    Assert.That(read.Wait(TimeSpan.FromSeconds(30)), Is.True, "Wait for the actual initial read, independently of connection/catalog latency.");
                    SetCounter(connection, "ScheduledTasks", 200, true);
                }
                finally
                {
                    resume.Set();
                    repair.GetAwaiter().GetResult();
                }

                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo("200:true"));
                Assert.That(InsertTask(connection), Is.EqualTo(201));
            });
        }

        [TestCase("INCREMENT BY -1")]
        [TestCase("CYCLE")]
        public void unusual_sequences_are_reported_and_left_unchanged(string alteration)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                var sequence = Sequence(connection, "ScheduledTasks");
                connection.Execute($"ALTER SEQUENCE {sequence} {alteration}");
                var state = State(connection, "ScheduledTasks");
                Assert.That(RepairWarnings(connection), Has.Some.Contains("Skipped automatic PostgreSQL ID counter check for public.\"ScheduledTasks\""));
                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(state));
            });
        }

        [Test]
        public void exhausted_id_range_is_nonfatal_and_other_tables_still_repair()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                InsertRepairPeers(connection);
                InsertTask(connection, int.MaxValue);
                var before = State(connection, "ScheduledTasks");
                var logs = Capture(() => Startup(connection.ConnectionString));
                AssertError(logs, "ScheduledTasks", "n/a");
                Assert.That(logs.Single(e => e.Level == LogLevel.Error).Exception.Message, Is.EqualTo("The Id range is exhausted."));
                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(before));
                AssertPeersRepaired(connection);
            });
        }

        [Test]
        public void every_visible_owned_id_counter_is_checked_without_a_model_mapping()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute("CREATE TABLE extra_counter (\"Id\" serial PRIMARY KEY); INSERT INTO extra_counter VALUES (100)");
                var logs = Capture(() => Startup(connection.ConnectionString));
                Assert.That(connection.ExecuteScalar<int>("INSERT INTO extra_counter DEFAULT VALUES RETURNING \"Id\""), Is.EqualTo(101));
                Assert.That(logs.Any(e => e.Level >= LogLevel.Warn && e.FormattedMessage.Contains("VersionInfo")), Is.False);
            });
        }

        [Test]
        public void migration_created_unmapped_import_claim_counter_is_repaired()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"INSERT INTO ""AuthorImportClaims"" (""Id"", ""ProviderId"", ""ClaimedAt"", ""LeaseSec"")
                    OVERRIDING SYSTEM VALUE VALUES (1, 'stored', 0, 300), (100, 'stored-high', 0, 300)");
                SetCounter(connection, "AuthorImportClaims", 1, false);
                Startup(connection.ConnectionString);
                var events = InterfaceProxy.Proxy<NzbDrone.Core.Messaging.Events.IEventAggregator>((_, _) => null);
                var repository = new NzbDrone.Core.Books.AuthorRepository(database, events, Logger);
                Assert.That(repository.TryClaimAuthorImport("new-claim"), Is.True);
                Assert.That(connection.ExecuteScalar<int>("SELECT \"Id\" FROM \"AuthorImportClaims\" WHERE \"ProviderId\"='new-claim'"), Is.EqualTo(101));
            });
        }

        [Test]
        public void connection_open_failure_is_left_to_the_callers_startup_error_handling()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString) { Database = "counter_missing_" + Guid.NewGuid().ToString("N") };
                var logs = Capture(() =>
                {
                    var error = Assert.Throws<PostgresException>(() => new MigrationController(Logger, null)
                        .Migrate(config.ConnectionString, new MigrationContext(MigrationType.Main), DatabaseType.PostgreSQL));
                    Assert.That(error.SqlState, Is.EqualTo(PostgresErrorCodes.InvalidCatalogName));
                });
                Assert.That(logs.Where(e => e.Level == LogLevel.Error), Is.Empty);
            });
        }

        [Test]
        public void serial_sequences_are_discovered_by_ownership_not_by_name()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"ALTER TABLE ""ScheduledTasks"" ALTER COLUMN ""Id"" DROP IDENTITY;
                    CREATE SEQUENCE ""odd counter name"" OWNED BY ""ScheduledTasks"".""Id"";
                    ALTER TABLE ""ScheduledTasks"" ALTER COLUMN ""Id"" SET DEFAULT nextval('""odd counter name""'::regclass)");
                InsertTask(connection, 100);
                Repair(connection);
                Assert.That(InsertTask(connection), Is.EqualTo(101));
            });
        }

        [Test]
        public void repair_follows_search_path_and_does_not_touch_a_shadowed_table()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"CREATE SCHEMA ""counter schema"";
                    CREATE TABLE ""counter schema"".""ScheduledTasks"" (""Id"" int GENERATED ALWAYS AS IDENTITY PRIMARY KEY);
                    INSERT INTO ""counter schema"".""ScheduledTasks"" OVERRIDING SYSTEM VALUE VALUES (200)");
                InsertTask(connection, 100);
                var state = State(connection, "ScheduledTasks");
                var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString) { SearchPath = "\"counter schema\", public" };
                PostgresSequenceRepair.Run(config.ConnectionString, Logger);
                Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(state), "The application resolves the other schema, so public's same-named table is not ours to change.");
                Assert.That(connection.ExecuteScalar<int>("INSERT INTO \"counter schema\".\"ScheduledTasks\" DEFAULT VALUES RETURNING \"Id\""), Is.EqualTo(201));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void missing_repair_permission_is_nonfatal_and_other_tables_still_repair(bool canWriteRows)
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                var role = "counter_" + Guid.NewGuid().ToString("N");
                var password = Guid.NewGuid().ToString("N");
                connection.Execute($"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT USAGE ON SCHEMA public TO {role}; GRANT SELECT ON ALL TABLES IN SCHEMA public TO {role}; GRANT SELECT ON ALL SEQUENCES IN SCHEMA public TO {role}");
                try
                {
                    var config = new NpgsqlConnectionStringBuilder(connection.ConnectionString) { Username = role, Password = password };
                    Startup(config.ConnectionString); // Healthy counters need no ALTER privilege.
                    InsertRepairPeers(connection);
                    connection.Execute($"ALTER TABLE \"Config\" OWNER TO {role}");
                    if (canWriteRows)
                    {
                        connection.Execute($"GRANT INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {role}");
                        using var writer = new NpgsqlConnection(config.ConnectionString);
                        writer.Open();
                        using var transaction = writer.BeginTransaction();
                        writer.Execute("LOCK TABLE \"ScheduledTasks\", \"Tags\" IN SHARE ROW EXCLUSIVE MODE", transaction: transaction);
                        transaction.Commit(); // Prove that this role passes LOCK, before testing ALTER ownership.
                    }
                    else
                    {
                        connection.Execute($"ALTER TABLE \"Tags\" OWNER TO {role}");
                    }
                    InsertTask(connection, 100);
                    var before = State(connection, "ScheduledTasks");
                    var logs = Capture(() => Startup(config.ConnectionString));
                    Assert.That(State(connection, "ScheduledTasks"), Is.EqualTo(before));
                    if (canWriteRows)
                    {
                        var errors = logs.Where(e => e.Level == LogLevel.Error).ToArray();
                        Assert.That(errors, Has.Length.EqualTo(2));
                        foreach (var error in errors)
                        {
                            var failure = (PostgresException)error.Exception;
                            Assert.That(failure.SqlState, Is.EqualTo(PostgresErrorCodes.InsufficientPrivilege));
                            Assert.That(failure.MessageText, Does.StartWith("must be owner of sequence"));
                        }
                        Assert.That(State(connection, "Tags"), Is.EqualTo("1:false"));
                        Assert.That(State(connection, "Config"), Is.EqualTo("10001:false"));
                    }
                    else
                    {
                        AssertError(logs, "ScheduledTasks", PostgresErrorCodes.InsufficientPrivilege);
                        AssertPeersRepaired(connection);
                    }
                }
                finally
                {
                    connection.Execute($"DROP OWNED BY {role}; DROP ROLE {role}");
                }
            });
        }

        [Test]
        public void repair_preserves_book_edition_file_relationships_and_allows_a_real_repository_insert()
        {
            DualDatabaseFixture.Run(true, database =>
            {
                using var connection = database.OpenConnection();
                connection.Execute(@"INSERT INTO ""Authors"" (""Id"", ""Name"", ""CleanName"", ""Path"", ""Monitored"", ""Added"")
                    OVERRIDING SYSTEM VALUE VALUES (100, 'Counter Author', 'counter author', '/fixture', true, CURRENT_TIMESTAMP);
                    INSERT INTO ""Books"" (""Id"", ""AuthorId"", ""Title"", ""CleanTitle"", ""MediaType"", ""AnyEditionOk"", ""Added"")
                    OVERRIDING SYSTEM VALUE VALUES (200, 100, 'Counter Book', 'counter book', 0, true, CURRENT_TIMESTAMP);
                    INSERT INTO ""Editions"" (""Id"", ""BookId"", ""Title"", ""Monitored"")
                    OVERRIDING SYSTEM VALUE VALUES (300, 200, 'Stored Edition', true);
                    INSERT INTO ""BookFiles"" (""Id"", ""EditionId"", ""Path"", ""Size"", ""Modified"", ""DateAdded"", ""Quality"", ""MediaInfo"", ""CalibreId"", ""Part"")
                    OVERRIDING SYSTEM VALUE VALUES (400, 300, '/fixture/book.m4b', 1234, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, '{}', '{}', 0, 1)");
                var names = new[] { "Authors", "Books", "Editions", "BookFiles" };
                var before = names.Select(table => connection.Query<string>($"SELECT row_to_json(t)::text FROM \"{table}\" t ORDER BY \"Id\"").ToArray()).ToArray();
                Repair(connection);
                for (var i = 0; i < names.Length; i++)
                {
                    Assert.That(connection.Query<string>($"SELECT row_to_json(t)::text FROM \"{names[i]}\" t ORDER BY \"Id\""), Is.EqualTo(before[i]), names[i]);
                }

                var events = InterfaceProxy.Proxy<NzbDrone.Core.Messaging.Events.IEventAggregator>((_, _) => null);
                var repository = new BasicRepository<NzbDrone.Core.Books.Edition>(database, events);
                var edition = repository.Insert(new NzbDrone.Core.Books.Edition { BookId = 200, Title = "New Edition", Monitored = false });
                Assert.That(edition.Id, Is.EqualTo(301));
                Assert.That(edition.BookId, Is.EqualTo(200));
                Assert.That(connection.ExecuteScalar<int>("SELECT \"EditionId\" FROM \"BookFiles\" WHERE \"Id\" = 400"), Is.EqualTo(300));
            });
        }

        [Test]
        public void sqlite_startup_does_not_run_postgres_repair()
        {
            DualDatabaseFixture.Run(false, database =>
            {
                using var connection = database.OpenConnection();
                var before = connection.Query<string>("SELECT name || ':' || seq FROM sqlite_sequence ORDER BY name").ToArray();
                var logs = Capture(() => Startup(connection.ConnectionString, postgres: false));
                Assert.That(logs.Where(e => e.Level >= LogLevel.Error ||
                    e.FormattedMessage.StartsWith("PostgreSQL ID counter", StringComparison.Ordinal)), Is.Empty);
                Assert.That(connection.Query<string>("SELECT name || ':' || seq FROM sqlite_sequence ORDER BY name"), Is.EqualTo(before));
            });
        }
    }
}
