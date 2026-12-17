namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// PostgreSQL statements for the ingest script. Writers take transaction advisory locks on the timeouts and sagas of the batch in
/// sorted order, so no two writers wait on each other in opposite order, and a repeated event is found after the first writer commits.
/// History is partitioned by day: retention drops whole partitions and costs no row deletes.
/// </summary>
sealed class PostgreSqlTimeoutsDialect(string schema) : TimeoutsSqlDialect(schema)
{
    const string PartitionPrefix = "TimeoutHistory_";

    readonly ConcurrentDictionary<DateOnly, bool> ensuredPartitions = new();

    public override string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    public override string DeleteBatch(string tableToken, string where) =>
        $"DELETE FROM {tableToken} WHERE ctid IN (SELECT ctid FROM {tableToken} WHERE {where} LIMIT {{1}})";

    public override bool IsDuplicateKey(Exception exception) => Any(exception, e => e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation });

    public override bool IsDeadlock(Exception exception) => Any(exception, e => e is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure });

    static bool Any(Exception? exception, Func<Exception, bool> predicate)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (predicate(e))
            {
                return true;
            }
        }

        return false;
    }

    const string CreateStage = """
        CREATE TEMP TABLE timeout_batch (
            ord int NOT NULL,
            event_type smallint NOT NULL,
            timeout_id text NULL,
            version bigint NOT NULL,
            rnk smallint NOT NULL,
            endpoint_name text NOT NULL,
            host_id text NULL,
            saga_type text NULL,
            saga_id text NULL,
            sent_utc timestamptz NOT NULL,
            received_utc timestamptz NOT NULL,
            control_queue text NULL,
            routing text NULL,
            operation_id text NULL,
            operation_key text NOT NULL,
            timeout_type text NULL,
            due_utc timestamptz NULL,
            message_id text NULL,
            correlation_value text NULL,
            payload_content_type text NULL,
            payload bytea NULL,
            reason text NULL,
            requested_change text NULL,
            protocol_major int NOT NULL,
            protocol_minor int NOT NULL,
            control_commands boolean NOT NULL DEFAULT true,
            skip boolean NOT NULL DEFAULT false
        ) ON COMMIT DROP;
        CREATE INDEX ON timeout_batch (ord);
        """;

    public override IReadOnlyList<IngestStep> IngestSteps { get; } = BuildSteps(schema);

    static IReadOnlyList<IngestStep> BuildSteps(string schema)
    {
        var literal = schema.Replace("'", "''", StringComparison.Ordinal);

        return
        [
            // Every timeout and saga of the batch is locked in one sorted pass. OFFSET 0 keeps the planner from flattening the sort away.
            new("lock-keys", IngestStepKind.Other, $"""
                SELECT pg_advisory_xact_lock(hashtextextended('{literal}:' || x.k, 0))
                FROM (
                    SELECT k FROM (
                        SELECT 't:' || timeout_id AS k FROM timeout_batch WHERE timeout_id IS NOT NULL
                        UNION
                        SELECT 's:' || endpoint_name || '/' || saga_id FROM timeout_batch WHERE event_type IN (0, 1, 5) AND saga_id IS NOT NULL
                    ) keys
                    ORDER BY k COLLATE "C"
                    OFFSET 0) x;
                """),

            new("mark-late", IngestStepKind.Other, """
                UPDATE timeout_batch b SET skip = true
                WHERE b.event_type IN (0, 1) AND b.saga_id IS NOT NULL
                  AND EXISTS (SELECT 1 FROM $Tombstones t WHERE t."EndpointName" = b.endpoint_name AND t."SagaId" = b.saga_id);
                """),

            // One net change per timeout: the event with the highest (version, rank) wins, and the highest-version request or reschedule
            // supplies the details. Ties go to the event that arrived first.
            new("net-change", IngestStepKind.Other, """
                CREATE TEMP TABLE net ON COMMIT DROP AS
                WITH st AS (
                    SELECT * FROM timeout_batch WHERE NOT skip AND timeout_id IS NOT NULL AND event_type IN (0, 1, 2, 3)
                ),
                w AS (SELECT ord, timeout_id, ROW_NUMBER() OVER (PARTITION BY timeout_id ORDER BY version DESC, rnk DESC, ord ASC) AS rn FROM st),
                c AS (SELECT ord, timeout_id, ROW_NUMBER() OVER (PARTITION BY timeout_id ORDER BY version DESC, ord ASC) AS rn FROM st WHERE event_type IN (0, 1)),
                q AS (SELECT ord, timeout_id, sent_utc, ROW_NUMBER() OVER (PARTITION BY timeout_id ORDER BY sent_utc ASC, ord ASC) AS rn FROM st WHERE event_type = 0)
                SELECT w.timeout_id, w.ord AS winner_ord, c.ord AS carrier_ord, q.ord AS request_ord, q.sent_utc AS requested_utc
                FROM w
                LEFT JOIN c ON c.timeout_id = w.timeout_id AND c.rn = 1
                LEFT JOIN q ON q.timeout_id = w.timeout_id AND q.rn = 1
                WHERE w.rn = 1;
                CREATE INDEX ON net (timeout_id);
                """),

            new("insert-timeouts", IngestStepKind.StateChange, """
                INSERT INTO $Timeouts ("TimeoutId", "Version", "Rank", "State", "EndpointName", "SagaType", "SagaId", "TimeoutType", "DueUtc", "RequestedUtc",
                                       "LastChangedUtc", "TerminalUtc", "ControlQueue", "ControlCommands", "Routing", "MessageId", "CorrelationValue", "PayloadContentType", "Payload", "DetailsVersion")
                SELECT n.timeout_id, w.version, w.rnk, CASE w.event_type WHEN 2 THEN 1 WHEN 3 THEN 2 ELSE 0 END, w.endpoint_name, w.saga_type, w.saga_id,
                       c.timeout_type, c.due_utc, n.requested_utc, w.sent_utc, CASE WHEN w.rnk = 1 THEN w.received_utc ELSE NULL END,
                       w.control_queue, w.control_commands, w.routing, c.message_id, COALESCE(r.correlation_value, c.correlation_value), c.payload_content_type, c.payload, c.version
                FROM net n
                INNER JOIN timeout_batch w ON w.ord = n.winner_ord
                LEFT JOIN timeout_batch c ON c.ord = n.carrier_ord
                LEFT JOIN timeout_batch r ON r.ord = n.request_ord
                WHERE NOT EXISTS (SELECT 1 FROM $Timeouts a WHERE a."TimeoutId" = n.timeout_id)
                ORDER BY n.timeout_id;
                """),

            new("update-state", IngestStepKind.StateChange, """
                UPDATE $Timeouts a SET
                    "Version" = w.version,
                    "Rank" = w.rnk,
                    "State" = CASE w.event_type WHEN 2 THEN 1 WHEN 3 THEN 2 ELSE 0 END,
                    "LastChangedUtc" = w.sent_utc,
                    "TerminalUtc" = CASE WHEN w.rnk = 1 THEN w.received_utc ELSE NULL END,
                    "ControlQueue" = COALESCE(w.control_queue, a."ControlQueue"),
                    "ControlCommands" = w.control_commands,
                    "Routing" = COALESCE(w.routing, a."Routing"),
                    "SagaType" = COALESCE(a."SagaType", w.saga_type),
                    "SagaId" = COALESCE(a."SagaId", w.saga_id)
                FROM net n
                INNER JOIN timeout_batch w ON w.ord = n.winner_ord
                WHERE n.timeout_id = a."TimeoutId"
                  AND (w.version > a."Version" OR (w.version = a."Version" AND w.rnk > a."Rank"));
                """),

            new("update-details", IngestStepKind.Other, """
                UPDATE $Timeouts a SET
                    "TimeoutType" = c.timeout_type,
                    "DueUtc" = c.due_utc,
                    "MessageId" = c.message_id,
                    "CorrelationValue" = COALESCE(a."CorrelationValue", c.correlation_value),
                    "PayloadContentType" = c.payload_content_type,
                    "Payload" = c.payload,
                    "DetailsVersion" = c.version
                FROM net n
                INNER JOIN timeout_batch c ON c.ord = n.carrier_ord
                WHERE n.timeout_id = a."TimeoutId" AND (a."DetailsVersion" IS NULL OR c.version > a."DetailsVersion");

                -- What only the request carries is merged from the request whatever its version and whenever it arrives.
                UPDATE $Timeouts a SET
                    "RequestedUtc" = COALESCE(a."RequestedUtc", n.requested_utc),
                    "CorrelationValue" = COALESCE(a."CorrelationValue", r.correlation_value)
                FROM net n
                LEFT JOIN timeout_batch r ON r.ord = n.request_ord
                WHERE n.timeout_id = a."TimeoutId"
                  AND ((a."RequestedUtc" IS NULL AND n.requested_utc IS NOT NULL) OR (a."CorrelationValue" IS NULL AND r.correlation_value IS NOT NULL));
                """),

            new("tombstones", IngestStepKind.Other, """
                INSERT INTO $Tombstones ("EndpointName", "SagaId", "CreatedUtc")
                SELECT b.endpoint_name, b.saga_id, MIN(b.received_utc)
                FROM timeout_batch b
                WHERE b.event_type = 5 AND b.saga_id IS NOT NULL
                GROUP BY b.endpoint_name, b.saga_id
                ORDER BY b.endpoint_name, b.saga_id
                ON CONFLICT ("EndpointName", "SagaId") DO NOTHING;
                """),

            new("complete-sagas", IngestStepKind.StateChange, """
                CREATE TEMP TABLE completed (timeout_id text NOT NULL, version bigint NOT NULL, sent_utc timestamptz NOT NULL, received_utc timestamptz NOT NULL) ON COMMIT DROP;

                WITH c AS (
                    SELECT endpoint_name, saga_id, MAX(sent_utc) AS sent_utc, MIN(received_utc) AS received_utc
                    FROM timeout_batch WHERE event_type = 5 AND saga_id IS NOT NULL
                    GROUP BY endpoint_name, saga_id),
                upd AS (
                    UPDATE $Timeouts a SET "State" = 3, "Rank" = 1, "LastChangedUtc" = c.sent_utc, "TerminalUtc" = c.received_utc
                    FROM c
                    WHERE a."EndpointName" = c.endpoint_name AND a."SagaId" = c.saga_id AND a."State" = 0
                    RETURNING a."TimeoutId", a."Version", c.sent_utc, c.received_utc)
                INSERT INTO completed SELECT * FROM upd;
                """),

            new("history-completed", IngestStepKind.History, """
                INSERT INTO $History ("TimeoutId", "Version", "EventType", "OperationKey", "ReceivedUtc", "SentUtc")
                SELECT c.timeout_id, c.version, 5, '', c.received_utc, c.sent_utc
                FROM completed c
                WHERE NOT EXISTS (SELECT 1 FROM $History h WHERE h."TimeoutId" = c.timeout_id AND h."Version" = c.version AND h."EventType" = 5 AND h."OperationKey" = '');
                """),

            new("history-events", IngestStepKind.History, """
                INSERT INTO $History ("TimeoutId", "Version", "EventType", "OperationKey", "ReceivedUtc", "SentUtc", "DueUtc", "OperationId", "Reason", "RequestedChange")
                SELECT x.timeout_id, x.version, x.event_type, x.operation_key, x.received_utc, x.sent_utc, x.due_utc, x.operation_id, x.reason, x.requested_change
                FROM (
                    SELECT DISTINCT ON (timeout_id, version, event_type, operation_key) *
                    FROM timeout_batch
                    WHERE timeout_id IS NOT NULL AND event_type <= 4
                    ORDER BY timeout_id, version, event_type, operation_key, ord) x
                WHERE NOT EXISTS (SELECT 1 FROM $History h WHERE h."TimeoutId" = x.timeout_id AND h."Version" = x.version AND h."EventType" = x.event_type AND h."OperationKey" = x.operation_key)
                ORDER BY x.timeout_id, x.version;
                """),

            new("operations", IngestStepKind.Operation, """
                UPDATE $Operations o SET
                    "Status" = CASE WHEN e.event_type = 4 THEN 2 ELSE 1 END,
                    "Reason" = CASE WHEN e.event_type = 4 THEN e.reason ELSE NULL END,
                    "CompletedUtc" = e.received_utc
                FROM (
                    SELECT DISTINCT ON (operation_id) operation_id, event_type, reason, received_utc
                    FROM timeout_batch WHERE operation_id IS NOT NULL AND event_type <= 4
                    ORDER BY operation_id, ord) e
                WHERE o."OperationId" = e.operation_id AND o."Status" = 0;
                """),

            // An instance counts as seen on any message. Its protocol version follows the message that was sent last.
            new("instances", IngestStepKind.Other, """
                INSERT INTO $Instances AS i ("EndpointName", "HostId", "ProtocolMajor", "ProtocolMinor", "ControlCommands", "LastSentUtc", "LastReceivedUtc")
                SELECT DISTINCT ON (endpoint_name, host_id) endpoint_name, host_id, protocol_major, protocol_minor, control_commands, sent_utc,
                       MAX(received_utc) OVER (PARTITION BY endpoint_name, host_id) AS received_utc
                FROM timeout_batch
                WHERE host_id IS NOT NULL AND (protocol_major > 0 OR protocol_minor > 0)
                ORDER BY endpoint_name, host_id, sent_utc DESC, ord DESC
                ON CONFLICT ("EndpointName", "HostId") DO UPDATE SET
                    "ProtocolMajor" = CASE WHEN EXCLUDED."LastSentUtc" > i."LastSentUtc" THEN EXCLUDED."ProtocolMajor" ELSE i."ProtocolMajor" END,
                    "ProtocolMinor" = CASE WHEN EXCLUDED."LastSentUtc" > i."LastSentUtc" THEN EXCLUDED."ProtocolMinor" ELSE i."ProtocolMinor" END,
                    "ControlCommands" = CASE WHEN EXCLUDED."LastSentUtc" > i."LastSentUtc" THEN EXCLUDED."ControlCommands" ELSE i."ControlCommands" END,
                    "LastSentUtc" = GREATEST(i."LastSentUtc", EXCLUDED."LastSentUtc"),
                    "LastReceivedUtc" = GREATEST(i."LastReceivedUtc", EXCLUDED."LastReceivedUtc")
                WHERE EXCLUDED."LastReceivedUtc" >= i."LastReceivedUtc" + interval '30 seconds'
                   OR (EXCLUDED."LastSentUtc" > i."LastSentUtc"
                       AND (EXCLUDED."ProtocolMajor" <> i."ProtocolMajor" OR EXCLUDED."ProtocolMinor" <> i."ProtocolMinor" OR EXCLUDED."ControlCommands" <> i."ControlCommands"
                            OR EXCLUDED."LastSentUtc" >= i."LastSentUtc" + interval '30 seconds'));
                """)
        ];
    }

    // ---------------------------------------------------------------- partitions

    public override async Task PrepareIngest(DbConnection connection, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default)
    {
        foreach (var day in events.Select(e => DateOnly.FromDateTime(e.ReceivedUtc)).Distinct())
        {
            if (!ensuredPartitions.ContainsKey(day))
            {
                await EnsurePartition(connection, day, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    async Task EnsurePartition(DbConnection connection, DateOnly day, CancellationToken cancellationToken)
    {
        var name = PartitionName(day);
        var from = day.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var to = day.AddDays(1).ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TABLE IF NOT EXISTS {Quote(Schema)}.{Quote(name)} PARTITION OF {Table("TimeoutHistory")} FOR VALUES FROM ('{from}+00') TO ('{to}+00')";

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        // Two hosts that create the same partition at the same moment collide on the relation name. The partition exists either way.
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.DuplicateTable or PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DeadlockDetected)
        {
            if (!await PartitionExists(connection, name, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }

        ensuredPartitions[day] = true;
    }

    async Task<bool> PartitionExists(DbConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @name";
        var schemaParameter = command.CreateParameter();
        schemaParameter.ParameterName = "schema";
        schemaParameter.Value = Schema;
        command.Parameters.Add(schemaParameter);
        var nameParameter = command.CreateParameter();
        nameParameter.ParameterName = "name";
        nameParameter.Value = name;
        command.Parameters.Add(nameParameter);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
    }

    static string PartitionName(DateOnly day) => PartitionPrefix + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    /// <summary>Retention granularity is the partition: a partition goes when its whole day is older than the retention cutoff.</summary>
    public override async Task<int> DeleteExpiredHistory(TimeoutsDbContext db, DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
    {
        var partitions = await db.Database.SqlQueryRaw<string>("""
            SELECT c.relname AS "Value"
            FROM pg_inherits i
            JOIN pg_class c ON c.oid = i.inhrelid
            JOIN pg_class p ON p.oid = i.inhparent
            JOIN pg_namespace n ON n.oid = p.relnamespace
            WHERE n.nspname = {0} AND p.relname = 'TimeoutHistory'
            """, Schema).ToListAsync(cancellationToken).ConfigureAwait(false);

        var removed = 0;

        foreach (var partition in partitions)
        {
            if (!partition.StartsWith(PartitionPrefix, StringComparison.Ordinal)
                || !DateOnly.TryParseExact(partition[PartitionPrefix.Length..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                continue;
            }

            var end = DateTime.SpecifyKind(day.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);

            if (end > cutoffUtc)
            {
                continue;
            }

            var table = $"{Quote(Schema)}.{Quote(partition)}";

            // The estimate is for the log and the caller's loop, and a partition that holds rows counts as at least one. It does not scan the partition that is about to go.
            var estimate = await db.Database.SqlQueryRaw<long>("SELECT GREATEST(c.reltuples, 0)::bigint AS \"Value\" FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = {0} AND c.relname = {1}", Schema, partition)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            // Both names are quoted identifiers: the schema is validated when the persistence is created, and the partition name matched the date pattern above.
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync($"ALTER TABLE {Table("TimeoutHistory")} DETACH PARTITION {table}", cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlRawAsync($"DROP TABLE {table}", cancellationToken).ConfigureAwait(false);
#pragma warning restore EF1002

            ensuredPartitions.TryRemove(day, out _);
            removed += (int)Math.Clamp(estimate, 1, int.MaxValue / 2);
        }

        return removed;
    }

    // ---------------------------------------------------------------- staging

    public override async Task Stage(DbConnection connection, DbTransaction transaction, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default)
    {
        await using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = CreateStage;
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var npgsql = (NpgsqlConnection)connection;

        await using var writer = await npgsql.BeginBinaryImportAsync(
            "COPY timeout_batch (ord, event_type, timeout_id, version, rnk, endpoint_name, host_id, saga_type, saga_id, sent_utc, received_utc, control_queue, routing, " +
            "operation_id, operation_key, timeout_type, due_utc, message_id, correlation_value, payload_content_type, payload, reason, requested_change, protocol_major, protocol_minor, control_commands) " +
            "FROM STDIN (FORMAT BINARY)", cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            await writer.StartRowAsync(cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(i, NpgsqlDbType.Integer, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync((short)e.EventType, NpgsqlDbType.Smallint, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.TimeoutId, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(e.Version, NpgsqlDbType.Bigint, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync((short)e.Rank, NpgsqlDbType.Smallint, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.EndpointName, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.HostId, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.SagaType, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.SagaId, cancellationToken).ConfigureAwait(false);
            await WriteTime(writer, e.SentUtc, cancellationToken).ConfigureAwait(false);
            await WriteTime(writer, e.ReceivedUtc, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.ControlQueue, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.Routing, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.OperationId, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, TimeoutEventRules.OperationKey(e.OperationId), cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.TimeoutType, cancellationToken).ConfigureAwait(false);
            await WriteTime(writer, e.DueUtc, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.TimeoutMessageId, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.CorrelationValue, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.Payload?.ContentType, cancellationToken).ConfigureAwait(false);
            if (e.Payload is null)
            {
                await writer.WriteNullAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await writer.WriteAsync(e.Payload.Bytes, NpgsqlDbType.Bytea, cancellationToken).ConfigureAwait(false);
            }

            await WriteText(writer, e.Reason, cancellationToken).ConfigureAwait(false);
            await WriteText(writer, e.RequestedChange, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(e.ProtocolMajor, NpgsqlDbType.Integer, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(e.ProtocolMinor, NpgsqlDbType.Integer, cancellationToken).ConfigureAwait(false);
            await writer.WriteAsync(e.ControlCommands, NpgsqlDbType.Boolean, cancellationToken).ConfigureAwait(false);
        }

        await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    static async Task WriteText(NpgsqlBinaryImporter writer, string? value, CancellationToken cancellationToken)
    {
        if (value is null)
        {
            await writer.WriteNullAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await writer.WriteAsync(value, NpgsqlDbType.Text, cancellationToken).ConfigureAwait(false);
        }
    }

    static async Task WriteTime(NpgsqlBinaryImporter writer, DateTime? value, CancellationToken cancellationToken)
    {
        if (value is null)
        {
            await writer.WriteNullAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await writer.WriteAsync(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc), NpgsqlDbType.TimestampTz, cancellationToken).ConfigureAwait(false);
        }
    }
}
