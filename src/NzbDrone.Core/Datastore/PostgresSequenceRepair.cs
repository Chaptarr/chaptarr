using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using NLog;
using Npgsql;

namespace NzbDrone.Core.Datastore
{
    internal static class PostgresSequenceRepair
    {
        // One read round trip on a healthy pass; never wait 30 seconds for every table.
        private static readonly TimeSpan PassBudget = TimeSpan.FromSeconds(30);
        private const int CommandTimeoutSeconds = 30;
        // The optimistic read mustn't repeat the full lock wait before per-table fallback.
        private const int PrefetchLockTimeoutMilliseconds = 250;
        // Ordinary autovacuum can yield after deadlock_timeout (normally 1 s).
        // Allow that handoff, but bound startup waiting; wraparound vacuum may not yield.
        private const int LockTimeoutMilliseconds = 2000;

        private sealed class Counter
        {
            public long TableId { get; set; }
            public string Table { get; set; }
            public string Sequence { get; set; }
            public bool Supported { get; set; }
            public long MaximumValue { get; set; }
        }

        private sealed class State
        {
            public long TableId { get; set; }
            public long? MaximumId { get; set; }
            public long LastValue { get; set; }
            public bool IsCalled { get; set; }

            public bool NeedsRepair => MaximumId.HasValue &&
                (LastValue < MaximumId.Value || (!IsCalled && LastValue == MaximumId.Value));
        }

        public static void Run(string connectionString, Logger logger, TimeSpan? passBudget = null,
            TimeProvider timeProvider = null, int lockTimeoutMilliseconds = LockTimeoutMilliseconds)
        {
            // Keep session settings out of the application pool. Let Open failures reach
            // DbFactory's existing connection retry instead of diagnosing them as drift.
            using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
            {
                Pooling = false,
                Enlist = false,
                CancellationTimeout = 2000
            }.ConnectionString);
            connection.Open();
            CheckCounters(connection, logger, passBudget ?? PassBudget, timeProvider ?? TimeProvider.System, lockTimeoutMilliseconds).GetAwaiter().GetResult();
        }

        private static async Task CheckCounters(NpgsqlConnection connection, Logger logger, TimeSpan passBudget, TimeProvider timeProvider, int lockTimeoutMilliseconds)
        {
            var timer = Stopwatch.StartNew();
            using var deadline = new CancellationTokenSource(passBudget, timeProvider);
            CommandDefinition Command(string sql, NpgsqlTransaction transaction = null) =>
                new(sql, transaction: transaction, commandTimeout: CommandTimeoutSeconds, cancellationToken: deadline.Token);

            List<Counter> counters;
            try
            {
                await connection.ExecuteAsync(Command($"SET lock_timeout = '{lockTimeoutMilliseconds}ms'; SET statement_timeout = '{CommandTimeoutSeconds}s'; SET idle_in_transaction_session_timeout = '20s'"))
                    .ConfigureAwait(false);

                // Include migration-created counters that have no mapped model. Follow the
                // application's search path and owned serial/identity dependencies, not names.
                counters = (await connection.QueryAsync<Counter>(Command(@"
                    SELECT t.oid::bigint AS ""TableId"",
                           format('%I.%I', n.nspname, t.relname) AS ""Table"",
                           CASE WHEN s.oid IS NOT NULL THEN format('%I.%I', sn.nspname, s.relname) END AS ""Sequence"",
                           COALESCE(t.relkind = 'r' AND s.relpersistence = 'p'
                             AND q.seqincrement = 1 AND q.seqcache = 1 AND NOT q.seqcycle
                             AND has_sequence_privilege(s.oid, 'SELECT') AND has_table_privilege(t.oid, 'SELECT')
                             AND a.atttypid IN ('int2'::regtype, 'int4'::regtype, 'int8'::regtype)
                             AND (a.attidentity IN ('a', 'd') OR pg_get_expr(d.adbin, d.adrelid) =
                               format('nextval(%L::regclass)', s.oid::regclass::text)), false) AS ""Supported"",
                           LEAST(q.seqmax, CASE a.atttypid WHEN 'int2'::regtype THEN 32767::bigint
                               WHEN 'int4'::regtype THEN 2147483647::bigint ELSE 9223372036854775807::bigint END) AS ""MaximumValue""
                    FROM pg_class t
                    JOIN pg_namespace n ON n.oid = t.relnamespace
                    JOIN pg_attribute a ON a.attrelid = t.oid AND a.attname = 'Id' AND NOT a.attisdropped
                    LEFT JOIN pg_attrdef d ON d.adrelid = t.oid AND d.adnum = a.attnum
                    LEFT JOIN pg_class s ON s.oid = pg_get_serial_sequence(format('%I.%I', n.nspname, t.relname), a.attname)::regclass
                    LEFT JOIN pg_namespace sn ON sn.oid = s.relnamespace
                    LEFT JOIN pg_sequence q ON q.seqrelid = s.oid
                    WHERE pg_table_is_visible(t.oid) AND n.nspname = ANY(current_schemas(false))
                      AND t.relkind = 'r' AND s.oid IS NOT NULL
                      AND EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = t.oid
                        AND i.indisprimary AND i.indisvalid AND i.indnkeyatts = 1 AND i.indkey[0] = a.attnum)
                    ORDER BY t.relname")).ConfigureAwait(false)).ToList();
            }
            catch (Exception ex)
            {
                if (deadline.IsCancellationRequested)
                {
                    logger.Warn(ex, "PostgreSQL ID counter pass stopped before inventory finished; no counters checked. Unchecked counters will be checked at next start.");
                }
                else
                {
                    logger.Error(ex, "PostgreSQL ID counter inventory failed (SQLSTATE {0}); remaining counters were not checked; retried at next start. Startup will continue.",
                        SqlState(ex));
                }

                logger.Info("PostgreSQL ID counter check finished: inventory unavailable, 0 repaired, 0 skipped, 1 failed in {0} ms", timer.ElapsedMilliseconds);
                return;
            }

            logger.Debug("PostgreSQL ID counter inventory: {0} tables in {1} ms", counters.Count, timer.ElapsedMilliseconds);

            var repaired = 0;
            var skipped = 0;
            var failed = 0;
            var processed = 0;
            bool CanContinue() => !deadline.IsCancellationRequested && connection.State == ConnectionState.Open;

            Dictionary<long, State> prefetched = null;
            var reads = counters.Where(counter => counter.Supported).Select(ReadSql).ToArray();
            if (reads.Length > 0 && CanContinue())
            {
                var check = Stopwatch.StartNew();
                try
                {
                    // Npgsql sends this as one implicit transaction. On failure PostgreSQL
                    // rolls back the shorter SET; on success the final SET restores the limit.
                    // The two-second wait remains available for individual checks and repairs.
                    var sql = $"SET lock_timeout = '{PrefetchLockTimeoutMilliseconds}ms'; " +
                        string.Join(" UNION ALL ", reads) + $"; SET lock_timeout = '{lockTimeoutMilliseconds}ms'";
                    prefetched = (await connection.QueryAsync<State>(Command(sql)).ConfigureAwait(false))
                        .ToDictionary(state => state.TableId);
                    logger.Debug("PostgreSQL ID counter prefetch: {0} tables in {1} ms", prefetched.Count, check.ElapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    if (CanContinue())
                    {
                        logger.Debug(ex, "PostgreSQL ID counter prefetch failed; checking counters individually.");
                    }
                    else
                    {
                        failed++;
                        logger.Error(ex, "PostgreSQL ID counter prefetch stopped (SQLSTATE {0}); no counters checked. Startup will continue.",
                            SqlState(ex));
                    }
                }
            }

            foreach (var counter in counters)
            {
                if (!CanContinue())
                {
                    break;
                }

                processed++;
                if (!counter.Supported)
                {
                    skipped++;
                    logger.Warn("Skipped automatic PostgreSQL ID counter check for {0}: requires an owned, logged sequence with increment 1, cache 1, no cycling, an integer Id and read permission. This table was left unchanged.", counter.Table);
                    continue;
                }

                var commitPending = false;
                State state = null;
                try
                {
                    if (prefetched?.TryGetValue(counter.TableId, out state) != true)
                    {
                        state = await connection.QuerySingleAsync<State>(Command(ReadSql(counter))).ConfigureAwait(false);
                    }

                    logger.Debug("PostgreSQL ID counter {0}: highest Id {1}, last value {2}, called {3}",
                        counter.Table, state.MaximumId, state.LastValue, state.IsCalled);
                    if (!state.NeedsRepair)
                    {
                        continue;
                    }

                    // Each repair is independent. Match INSERT's lock order, also exclude
                    // direct nextval callers, then re-read so another writer is never rewound.
                    using var transaction = await connection.BeginTransactionAsync(deadline.Token).ConfigureAwait(false);
                    var committed = false;
                    try
                    {
                        await connection.ExecuteAsync(Command($"LOCK TABLE {counter.Table} IN SHARE ROW EXCLUSIVE MODE; ALTER SEQUENCE {counter.Sequence} NO CYCLE", transaction))
                            .ConfigureAwait(false);
                        state = await connection.QuerySingleAsync<State>(Command(ReadSql(counter), transaction)).ConfigureAwait(false);
                        if (!state.NeedsRepair)
                        {
                            continue;
                        }

                        if (state.MaximumId.Value >= counter.MaximumValue)
                        {
                            throw new InvalidOperationException("The Id range is exhausted.");
                        }

                        var next = state.MaximumId.Value + 1;
                        // RESTART rolls back with this table's transaction; setval does not.
                        await connection.ExecuteAsync(Command($"ALTER SEQUENCE {counter.Sequence} RESTART WITH {next}", transaction)).ConfigureAwait(false);
                        commitPending = true;
                        await transaction.CommitAsync(deadline.Token).ConfigureAwait(false);
                        commitPending = false;
                        committed = true;
                        repaired++;
                        logger.Warn("Repaired PostgreSQL ID counter for {0}: last value {1} (called {2}), highest Id {3}, next Id {4}. Existing row IDs were not changed.",
                            counter.Table, state.LastValue, state.IsCalled, state.MaximumId, next);
                    }
                    finally
                    {
                        if (!committed && connection.State == ConnectionState.Open)
                        {
                            try
                            {
                                await transaction.RollbackAsync(deadline.Token).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                // Do not let disposal send an unbounded ROLLBACK after
                                // the deadline. Closing this unpooled session releases its locks.
                                logger.Debug(ex, "Closing the PostgreSQL ID counter connection after an incomplete rollback.");
                                await connection.CloseAsync().ConfigureAwait(false);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    // A lost COMMIT acknowledgement cannot honestly be called unchanged.
                    var outcome = commitPending && ex is not PostgresException ? "commit outcome unknown" : "left unchanged";
                    LogFailure(logger, counter, ex, outcome);
                    if (!CanContinue())
                    {
                        // If the initial read was interrupted, this table was never checked.
                        if (state == null)
                        {
                            processed--;
                        }

                        break;
                    }
                }
            }

            if (processed < counters.Count)
            {
                logger.Warn("PostgreSQL ID counter pass stopped: {0} of {1} tables processed; {2} not checked. Unchecked counters will be checked at next start.",
                    processed, counters.Count, counters.Count - processed);
            }

            logger.Info("PostgreSQL ID counter check finished: {0} inventoried, {1} processed, {2} repaired, {3} skipped, {4} failed in {5} ms",
                counters.Count, processed, repaired, skipped, failed, timer.ElapsedMilliseconds);
        }

        private static string ReadSql(Counter counter) => FormattableString.Invariant($@"
            SELECT {counter.TableId}::bigint AS ""TableId"",
                   (SELECT MAX(""Id"")::bigint FROM {counter.Table}) AS ""MaximumId"",
                   last_value AS ""LastValue"", is_called AS ""IsCalled"" FROM {counter.Sequence}");

        private static void LogFailure(Logger logger, Counter counter, Exception exception, string outcome) =>
            logger.Error(exception, "PostgreSQL ID counter repair failed for {0} (SQLSTATE {1}); {2}; retried at next start. Startup will continue.",
                counter.Table, SqlState(exception), outcome);

        private static string SqlState(Exception exception) => exception is PostgresException postgres ? postgres.SqlState : "n/a";
    }
}
