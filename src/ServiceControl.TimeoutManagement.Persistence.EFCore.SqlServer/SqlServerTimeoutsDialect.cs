namespace ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// SQL Server statements for the ingest script. A batch is copied into <c>#TimeoutBatch</c>, reduced to one net change per timeout,
/// and applied with set-based statements. Row locks of existing timeouts are taken in key order through a forced loop join, so
/// two writers never wait on each other in opposite order.
/// </summary>
sealed class SqlServerTimeoutsDialect(string schema) : TimeoutsSqlDialect(schema)
{
    public override string Quote(string identifier) => $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    public override string DeleteBatch(string tableToken, string where) => $"DELETE TOP ({{1}}) FROM {tableToken} WHERE {where}";

    public override bool IsDuplicateKey(Exception exception) => Any(exception, e => e is SqlException { Number: 2601 or 2627 });

    public override bool IsDeadlock(Exception exception) => Any(exception, e => e is SqlException { Number: 1205 });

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

    // The staging table uses the identifier collation for IDs, so comparisons with the real tables need no conversion,
    // and the database collation for names, because tempdb can have another one.
    const string CreateStage = """
        CREATE TABLE #TimeoutBatch (
            Ord int NOT NULL,
            EventType tinyint NOT NULL,
            TimeoutId nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
            [Version] bigint NOT NULL,
            Rnk tinyint NOT NULL,
            EndpointName nvarchar(400) COLLATE DATABASE_DEFAULT NOT NULL,
            HostId nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
            SagaType nvarchar(400) COLLATE DATABASE_DEFAULT NULL,
            SagaId nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
            SentUtc datetime2(7) NOT NULL,
            ReceivedUtc datetime2(7) NOT NULL,
            ControlQueue nvarchar(400) COLLATE DATABASE_DEFAULT NULL,
            Routing nvarchar(2000) COLLATE DATABASE_DEFAULT NULL,
            OperationId nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
            OperationKey nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
            TimeoutType nvarchar(400) COLLATE DATABASE_DEFAULT NULL,
            DueUtc datetime2(7) NULL,
            MessageId nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
            CorrelationValue nvarchar(1024) COLLATE DATABASE_DEFAULT NULL,
            PayloadContentType nvarchar(128) COLLATE DATABASE_DEFAULT NULL,
            Payload varbinary(max) NULL,
            Reason nvarchar(256) COLLATE DATABASE_DEFAULT NULL,
            RequestedChange nvarchar(256) COLLATE DATABASE_DEFAULT NULL,
            ProtocolMajor int NOT NULL,
            ProtocolMinor int NOT NULL,
            ControlCommands bit NOT NULL DEFAULT 1,
            [Skip] bit NOT NULL DEFAULT 0
        );
        CREATE UNIQUE CLUSTERED INDEX CX_TimeoutBatch ON #TimeoutBatch (Ord);
        """;

    static bool HasSagaCompletion(IReadOnlyList<TimeoutEvent> events) => events.Any(e => e.EventType == TimeoutEventType.SagaCompleted);

    public override IReadOnlyList<IngestStep> IngestSteps { get; } =
    [
        // Writers that touch the same timeout or saga must not interleave, and rows that do not exist yet cannot be locked, so each timeout and saga of the
        // batch maps to one of 8192 application locks and the batch takes them in ascending order. Writers whose batches share no lock run side by side,
        // and two writers can never wait on each other in opposite order, whatever rows they go on to touch.
        new("lock-keys", IngestStepKind.Other, """
            SELECT DISTINCT (CHECKSUM(k.LockKey) & 2147483647) % 8192 AS Stripe
            INTO #Stripes
            FROM (
                SELECT CAST(N't:' + TimeoutId AS nvarchar(500)) COLLATE Latin1_General_100_BIN2 AS LockKey FROM #TimeoutBatch WHERE TimeoutId IS NOT NULL
                UNION
                SELECT CAST(N's:' + EndpointName + N'/' + SagaId AS nvarchar(500)) COLLATE Latin1_General_100_BIN2 FROM #TimeoutBatch WHERE EventType IN (0, 1, 5) AND SagaId IS NOT NULL
            ) k;

            DECLARE @stripe int = -1, @resource nvarchar(255), @result int;
            WHILE 1 = 1
            BEGIN
                SELECT TOP (1) @stripe = Stripe FROM #Stripes WHERE Stripe > @stripe ORDER BY Stripe;
                IF @@ROWCOUNT = 0 BREAK;

                SET @resource = N'timeouts:$SchemaName:' + CAST(@stripe AS nvarchar(10));
                EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
                IF @result < 0 THROW 51000, 'The timeout locks of a batch could not be taken within 60 seconds.', 1;
            END
            """),

        // A request or reschedule for a saga that completed before this batch is late. It adds history and nothing else.
        new("mark-late", IngestStepKind.Other, """
            UPDATE b SET [Skip] = 1
            FROM #TimeoutBatch b
            WHERE b.EventType IN (0, 1) AND b.SagaId IS NOT NULL
              AND EXISTS (SELECT 1 FROM $Tombstones t WHERE t.EndpointName = b.EndpointName AND t.SagaId = b.SagaId);
            """),

        // One net change per timeout: the event with the highest (version, rank) wins, and the highest-version request or reschedule
        // supplies the details. Ties go to the event that arrived first.
        new("net-change", IngestStepKind.Other, """
            ;WITH st AS (
                SELECT * FROM #TimeoutBatch WHERE [Skip] = 0 AND TimeoutId IS NOT NULL AND EventType IN (0, 1, 2, 3)
            ),
            w AS (SELECT Ord, TimeoutId, ROW_NUMBER() OVER (PARTITION BY TimeoutId ORDER BY [Version] DESC, Rnk DESC, Ord ASC) AS rn FROM st),
            c AS (SELECT Ord, TimeoutId, ROW_NUMBER() OVER (PARTITION BY TimeoutId ORDER BY [Version] DESC, Ord ASC) AS rn FROM st WHERE EventType IN (0, 1)),
            q AS (SELECT Ord, TimeoutId, SentUtc, ROW_NUMBER() OVER (PARTITION BY TimeoutId ORDER BY SentUtc ASC, Ord ASC) AS rn FROM st WHERE EventType = 0)
            SELECT w.TimeoutId, w.Ord AS WinnerOrd, c.Ord AS CarrierOrd, q.Ord AS RequestOrd, q.SentUtc AS RequestedUtc
            INTO #Net
            FROM w
            LEFT JOIN c ON c.TimeoutId = w.TimeoutId AND c.rn = 1
            LEFT JOIN q ON q.TimeoutId = w.TimeoutId AND q.rn = 1
            WHERE w.rn = 1;

            CREATE UNIQUE CLUSTERED INDEX CX_Net ON #Net (TimeoutId);
            """),

        // Rows are inserted before they are updated. A row that another writer inserted since the lock step makes the insert skip it, and the updates
        // below then apply this batch to that row, so no change of a batch is dropped whichever writer inserted first.
        new("insert-timeouts", IngestStepKind.StateChange, """
            INSERT INTO $Timeouts (TimeoutId, [Version], [Rank], [State], EndpointName, SagaType, SagaId, TimeoutType, DueUtc, RequestedUtc,
                                   LastChangedUtc, TerminalUtc, ControlQueue, ControlCommands, Routing, MessageId, CorrelationValue, PayloadContentType, Payload, DetailsVersion)
            SELECT n.TimeoutId, w.[Version], w.Rnk, CASE w.EventType WHEN 2 THEN 1 WHEN 3 THEN 2 ELSE 0 END, w.EndpointName, w.SagaType, w.SagaId,
                   c.TimeoutType, c.DueUtc, n.RequestedUtc, w.SentUtc, CASE WHEN w.Rnk = 1 THEN w.ReceivedUtc ELSE NULL END,
                   w.ControlQueue, w.ControlCommands, w.Routing, c.MessageId, COALESCE(r.CorrelationValue, c.CorrelationValue), c.PayloadContentType, c.Payload, c.[Version]
            FROM #Net n
            INNER JOIN #TimeoutBatch w ON w.Ord = n.WinnerOrd
            LEFT JOIN #TimeoutBatch c ON c.Ord = n.CarrierOrd
            LEFT JOIN #TimeoutBatch r ON r.Ord = n.RequestOrd
            WHERE NOT EXISTS (SELECT 1 FROM $Timeouts a WHERE a.TimeoutId = n.TimeoutId)
            ORDER BY n.TimeoutId;
            """),

        new("update-state", IngestStepKind.StateChange, """
            UPDATE a SET
                [Version] = w.[Version],
                [Rank] = w.Rnk,
                [State] = CASE w.EventType WHEN 2 THEN 1 WHEN 3 THEN 2 ELSE 0 END,
                LastChangedUtc = w.SentUtc,
                TerminalUtc = CASE WHEN w.Rnk = 1 THEN w.ReceivedUtc ELSE NULL END,
                ControlQueue = COALESCE(w.ControlQueue, a.ControlQueue),
                ControlCommands = w.ControlCommands,
                Routing = COALESCE(w.Routing, a.Routing),
                SagaType = COALESCE(a.SagaType, w.SagaType),
                SagaId = COALESCE(a.SagaId, w.SagaId)
            FROM $Timeouts a
            INNER JOIN #Net n ON n.TimeoutId = a.TimeoutId
            INNER JOIN #TimeoutBatch w ON w.Ord = n.WinnerOrd
            WHERE w.[Version] > a.[Version] OR (w.[Version] = a.[Version] AND w.Rnk > a.[Rank]);
            """),

        new("update-details", IngestStepKind.Other, """
            UPDATE a SET
                TimeoutType = c.TimeoutType,
                DueUtc = c.DueUtc,
                MessageId = c.MessageId,
                CorrelationValue = COALESCE(a.CorrelationValue, c.CorrelationValue),
                PayloadContentType = c.PayloadContentType,
                Payload = c.Payload,
                DetailsVersion = c.[Version]
            FROM $Timeouts a
            INNER JOIN #Net n ON n.TimeoutId = a.TimeoutId
            INNER JOIN #TimeoutBatch c ON c.Ord = n.CarrierOrd
            WHERE a.DetailsVersion IS NULL OR c.[Version] > a.DetailsVersion;

            -- What only the request carries is merged from the request whatever its version and whenever it arrives.
            UPDATE a SET
                RequestedUtc = COALESCE(a.RequestedUtc, n.RequestedUtc),
                CorrelationValue = COALESCE(a.CorrelationValue, r.CorrelationValue)
            FROM $Timeouts a
            INNER JOIN #Net n ON n.TimeoutId = a.TimeoutId
            LEFT JOIN #TimeoutBatch r ON r.Ord = n.RequestOrd
            WHERE (a.RequestedUtc IS NULL AND n.RequestedUtc IS NOT NULL) OR (a.CorrelationValue IS NULL AND r.CorrelationValue IS NOT NULL);
            """),

        // A completion ends the pending timeouts of the saga, and records the tombstone that makes later requests harmless.
        new("tombstones", IngestStepKind.Other, """
            INSERT INTO $Tombstones (EndpointName, SagaId, CreatedUtc)
            SELECT b.EndpointName, b.SagaId, MIN(b.ReceivedUtc)
            FROM #TimeoutBatch b
            WHERE b.EventType = 5 AND b.SagaId IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM $Tombstones t WHERE t.EndpointName = b.EndpointName AND t.SagaId = b.SagaId)
            GROUP BY b.EndpointName, b.SagaId
            ORDER BY b.EndpointName, b.SagaId;
            """, HasSagaCompletion),

        new("complete-sagas", IngestStepKind.StateChange, """
            CREATE TABLE #Completed (TimeoutId nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, [Version] bigint NOT NULL, SentUtc datetime2(7) NOT NULL, ReceivedUtc datetime2(7) NOT NULL);

            UPDATE a SET [State] = 3, [Rank] = 1, LastChangedUtc = c.SentUtc, TerminalUtc = c.ReceivedUtc
            OUTPUT inserted.TimeoutId, inserted.[Version], c.SentUtc, c.ReceivedUtc INTO #Completed
            FROM $Timeouts a
            INNER JOIN (
                SELECT EndpointName, SagaId, MAX(SentUtc) AS SentUtc, MIN(ReceivedUtc) AS ReceivedUtc
                FROM #TimeoutBatch WHERE EventType = 5 AND SagaId IS NOT NULL
                GROUP BY EndpointName, SagaId) c ON c.EndpointName = a.EndpointName AND c.SagaId = a.SagaId
            WHERE a.[State] = 0;
            """, HasSagaCompletion),

        new("history-completed", IngestStepKind.History, """
            INSERT INTO $History (TimeoutId, [Version], EventType, OperationKey, ReceivedUtc, SentUtc)
            SELECT c.TimeoutId, c.[Version], 5, N'', c.ReceivedUtc, c.SentUtc
            FROM #Completed c
            WHERE NOT EXISTS (SELECT 1 FROM $History h WHERE h.TimeoutId = c.TimeoutId AND h.[Version] = c.[Version] AND h.EventType = 5 AND h.OperationKey = N'');
            """, HasSagaCompletion),

        // Two writers that append the same event are serialized by the application lock of its timeout, so the lookup finds the first one's row.
        new("history-events", IngestStepKind.History, """
            INSERT INTO $History (TimeoutId, [Version], EventType, OperationKey, ReceivedUtc, SentUtc, DueUtc, OperationId, Reason, RequestedChange)
            SELECT x.TimeoutId, x.[Version], x.EventType, x.OperationKey, x.ReceivedUtc, x.SentUtc, x.DueUtc, x.OperationId, x.Reason, x.RequestedChange
            FROM (
                SELECT b.*, ROW_NUMBER() OVER (PARTITION BY b.TimeoutId, b.[Version], b.EventType, b.OperationKey ORDER BY b.Ord) AS rn
                FROM #TimeoutBatch b WHERE b.TimeoutId IS NOT NULL AND b.EventType <= 4) x
            WHERE x.rn = 1
              AND NOT EXISTS (SELECT 1 FROM $History h WHERE h.TimeoutId = x.TimeoutId AND h.[Version] = x.[Version] AND h.EventType = x.EventType AND h.OperationKey = x.OperationKey)
            ORDER BY x.TimeoutId, x.[Version];
            """),

        // The first event that carries an operation ID settles the operation, whether or not it changed the timeout.
        new("operations", IngestStepKind.Operation, """
            UPDATE o SET
                [Status] = CASE WHEN e.EventType = 4 THEN 2 ELSE 1 END,
                Reason = CASE WHEN e.EventType = 4 THEN e.Reason ELSE NULL END,
                CompletedUtc = e.ReceivedUtc
            FROM $Operations o
            INNER JOIN (
                SELECT OperationId, EventType, Reason, ReceivedUtc, ROW_NUMBER() OVER (PARTITION BY OperationId ORDER BY Ord) AS rn
                FROM #TimeoutBatch WHERE OperationId IS NOT NULL AND EventType <= 4) e ON e.OperationId = o.OperationId AND e.rn = 1
            WHERE o.[Status] = 0;
            """, events => events.Any(e => e.OperationId is not null)),

        // An instance counts as seen on any message. Its protocol version follows the message that was sent last. Every batch of a busy endpoint carries a message of
        // the same instance, so the row is written only when something changed or 30 seconds passed, which keeps it from serializing the writers.
        new("instances-seen", IngestStepKind.Other, """
            ;WITH latest AS (
                SELECT EndpointName, HostId, MAX(ReceivedUtc) AS ReceivedUtc
                FROM #TimeoutBatch WHERE HostId IS NOT NULL AND (ProtocolMajor > 0 OR ProtocolMinor > 0)
                GROUP BY EndpointName, HostId)
            UPDATE i SET LastReceivedUtc = l.ReceivedUtc
            FROM $Instances i
            INNER JOIN latest l ON l.EndpointName = i.EndpointName AND l.HostId = i.HostId
            WHERE l.ReceivedUtc >= DATEADD(second, 30, i.LastReceivedUtc);
            """),

        new("instances-protocol", IngestStepKind.Other, """
            ;WITH latest AS (
                SELECT EndpointName, HostId, ProtocolMajor, ProtocolMinor, ControlCommands, SentUtc, ReceivedUtc,
                       ROW_NUMBER() OVER (PARTITION BY EndpointName, HostId ORDER BY SentUtc DESC, Ord DESC) AS rn
                FROM #TimeoutBatch WHERE HostId IS NOT NULL AND (ProtocolMajor > 0 OR ProtocolMinor > 0))
            UPDATE i SET ProtocolMajor = l.ProtocolMajor, ProtocolMinor = l.ProtocolMinor, ControlCommands = l.ControlCommands, LastSentUtc = l.SentUtc
            FROM $Instances i
            INNER JOIN latest l ON l.EndpointName = i.EndpointName AND l.HostId = i.HostId AND l.rn = 1
            WHERE l.SentUtc > i.LastSentUtc
              AND (l.ProtocolMajor <> i.ProtocolMajor OR l.ProtocolMinor <> i.ProtocolMinor OR l.ControlCommands <> i.ControlCommands OR l.SentUtc >= DATEADD(second, 30, i.LastSentUtc));

            ;WITH latest AS (
                SELECT EndpointName, HostId, ProtocolMajor, ProtocolMinor, ControlCommands, SentUtc, ReceivedUtc,
                       ROW_NUMBER() OVER (PARTITION BY EndpointName, HostId ORDER BY SentUtc DESC, Ord DESC) AS rn
                FROM #TimeoutBatch WHERE HostId IS NOT NULL AND (ProtocolMajor > 0 OR ProtocolMinor > 0))
            INSERT INTO $Instances (EndpointName, HostId, ProtocolMajor, ProtocolMinor, ControlCommands, LastSentUtc, LastReceivedUtc)
            SELECT l.EndpointName, l.HostId, l.ProtocolMajor, l.ProtocolMinor, l.ControlCommands, l.SentUtc, l.ReceivedUtc
            FROM latest l
            WHERE l.rn = 1 AND NOT EXISTS (SELECT 1 FROM $Instances i WHERE i.EndpointName = l.EndpointName AND i.HostId = l.HostId)
            ORDER BY l.EndpointName, l.HostId;
            """)
    ];

    public override async Task Stage(DbConnection connection, DbTransaction transaction, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default)
    {
        await using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = CreateStage;
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        using var table = new DataTable();
        foreach (var (name, type) in Columns)
        {
            table.Columns.Add(name, type);
        }

        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            table.Rows.Add(
                i, (byte)e.EventType, (object?)e.TimeoutId ?? DBNull.Value, e.Version, (byte)e.Rank, e.EndpointName, (object?)e.HostId ?? DBNull.Value,
                (object?)e.SagaType ?? DBNull.Value, (object?)e.SagaId ?? DBNull.Value, e.SentUtc, e.ReceivedUtc,
                (object?)e.ControlQueue ?? DBNull.Value, (object?)e.Routing ?? DBNull.Value, (object?)e.OperationId ?? DBNull.Value,
                TimeoutEventRules.OperationKey(e.OperationId), (object?)e.TimeoutType ?? DBNull.Value, (object?)e.DueUtc ?? DBNull.Value,
                (object?)e.TimeoutMessageId ?? DBNull.Value, (object?)e.CorrelationValue ?? DBNull.Value,
                (object?)e.Payload?.ContentType ?? DBNull.Value, (object?)e.Payload?.Bytes ?? DBNull.Value,
                (object?)e.Reason ?? DBNull.Value, (object?)e.RequestedChange ?? DBNull.Value, e.ProtocolMajor, e.ProtocolMinor, e.ControlCommands);
        }

        using var bulk = new SqlBulkCopy((SqlConnection)connection, SqlBulkCopyOptions.Default, (SqlTransaction)transaction)
        {
            DestinationTableName = "#TimeoutBatch",
            BulkCopyTimeout = 0
        };

        foreach (var (name, _) in Columns)
        {
            bulk.ColumnMappings.Add(name, name);
        }

        await bulk.WriteToServerAsync(table, cancellationToken).ConfigureAwait(false);
    }

    static readonly (string Name, Type Type)[] Columns =
    [
        ("Ord", typeof(int)), ("EventType", typeof(byte)), ("TimeoutId", typeof(string)), ("Version", typeof(long)), ("Rnk", typeof(byte)),
        ("EndpointName", typeof(string)), ("HostId", typeof(string)), ("SagaType", typeof(string)), ("SagaId", typeof(string)),
        ("SentUtc", typeof(DateTime)), ("ReceivedUtc", typeof(DateTime)), ("ControlQueue", typeof(string)), ("Routing", typeof(string)),
        ("OperationId", typeof(string)), ("OperationKey", typeof(string)), ("TimeoutType", typeof(string)), ("DueUtc", typeof(DateTime)),
        ("MessageId", typeof(string)), ("CorrelationValue", typeof(string)), ("PayloadContentType", typeof(string)), ("Payload", typeof(byte[])),
        ("Reason", typeof(string)), ("RequestedChange", typeof(string)), ("ProtocolMajor", typeof(int)), ("ProtocolMinor", typeof(int)), ("ControlCommands", typeof(bool))
    ];
}
