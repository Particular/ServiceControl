namespace ServiceControl.TimeoutManagement.Persistence.EFCore;

using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ServiceControl.TimeoutManagement.Persistence;

public interface ITimeoutsDbContextFactory
{
    TimeoutsDbContext Create();
}

/// <summary>
/// The relational implementation of the component's storage, for every provider. A batch of events is staged into a
/// temporary table and applied with set-based statements in one transaction, ordered so that two writers take row locks
/// in the same order. Each public method owns its context and commits before it returns.
/// </summary>
public sealed class EfTimeoutManagementStore(ITimeoutsDbContextFactory contextFactory, TimeoutsSqlDialect dialect)
    : ITimeoutManagementStore, IParkedMessageStore, ITimeoutMaintenanceStore
{
    const int MaxIngestAttempts = 5;

    /// <summary>Called inside the ingest transaction after the staging and after each statement of the script. Tests use it to hold one writer still while another one runs.</summary>
    internal Func<string, Task>? AfterIngestStep { get; set; }

    long retries;

    /// <summary>How many batches were repeated after a deadlock or a key conflict since the store was created.</summary>
    public long IngestRetries => Interlocked.Read(ref retries);
    const string ParkedDroppedKey = "parked-dropped";

    // ---------------------------------------------------------------- ingest

    public async Task<IngestResult> Ingest(IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0)
        {
            return new IngestResult(0, 0, 0, 0);
        }

        return (await IngestWithRetry(events, null, cancellationToken).ConfigureAwait(false))!;
    }

    // Null means that a parked message of the claim is gone and nothing was applied.
    async Task<IngestResult?> IngestWithRetry(IReadOnlyList<TimeoutEvent> events, IReadOnlyCollection<long>? parkedClaim, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await IngestOnce(events, parkedClaim, cancellationToken).ConfigureAwait(false);
            }
            // Two writers that insert the same new timeout, or the same tombstone, collide on the key. Neither may lose its batch, and the
            // second attempt finds the row and updates it. A deadlock victim is retried for the same reason.
            catch (Exception e) when (!cancellationToken.IsCancellationRequested && attempt < MaxIngestAttempts && (dialect.IsDuplicateKey(e) || dialect.IsDeadlock(e)))
            {
                Interlocked.Increment(ref retries);
                await Task.Delay(TimeSpan.FromMilliseconds(20 * attempt * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    async Task<IngestResult?> IngestOnce(IReadOnlyList<TimeoutEvent> events, IReadOnlyCollection<long>? parkedClaim, CancellationToken cancellationToken)
    {
        await using var db = contextFactory.Create();
        var connection = db.Database.GetDbConnection();

        await dialect.PrepareIngest(await OpenAsync(connection, cancellationToken).ConfigureAwait(false), events, cancellationToken).ConfigureAwait(false);

        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync<IngestResult?>(async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
            var dbTransaction = transaction.GetDbTransaction();

            // Deleting the parked rows first takes their row locks, so retention cannot drop a message between this claim and the commit,
            // and a row that retention already dropped is not claimed.
            if (parkedClaim is not null)
            {
                var seqs = parkedClaim.ToList();
                var claimed = await db.Parked.Where(p => seqs.Contains(p.Seq)).ExecuteDeleteAsync(token).ConfigureAwait(false);

                if (claimed != seqs.Count)
                {
                    return null;
                }
            }

            await dialect.Stage(connection, dbTransaction, events, token).ConfigureAwait(false);

            if (AfterIngestStep is { } afterStage)
            {
                await afterStage("stage").ConfigureAwait(false);
            }

            var stateChanges = 0;
            var history = 0;
            var operations = 0;

            foreach (var step in dialect.IngestSteps)
            {
                if (step.AppliesTo is { } appliesTo && !appliesTo(events))
                {
                    continue;
                }

                await using var command = connection.CreateCommand();
                command.Transaction = dbTransaction;
                command.CommandText = dialect.Expand(step.Sql);
                command.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;

                var rows = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);

                if (AfterIngestStep is { } afterStep)
                {
                    await afterStep(step.Name).ConfigureAwait(false);
                }

                switch (step.Kind)
                {
                    case IngestStepKind.StateChange:
                        stateChanges += Math.Max(rows, 0);
                        break;
                    case IngestStepKind.History:
                        history += Math.Max(rows, 0);
                        break;
                    case IngestStepKind.Operation:
                        operations += Math.Max(rows, 0);
                        break;
                    case IngestStepKind.Other:
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown ingest step kind {step.Kind}.");
                }
            }

            await transaction.CommitAsync(token).ConfigureAwait(false);

            return new IngestResult(events.Count, stateChanges, history, operations);
        }, cancellationToken).ConfigureAwait(false);
    }

    static async Task<DbConnection> OpenAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return connection;
    }

    // ---------------------------------------------------------------- queries

    public async Task<TimeoutPage> List(TimeoutListQuery query, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var cutoff = query.NowUtc - query.OverdueGracePeriod;
        var failed = query.FailedTimeoutIds.ToList();

        IQueryable<TimeoutEntity> timeouts = db.Timeouts.AsNoTracking();

        // All is the active timeouts and the finished ones that retention still keeps. A forgotten timeout is no longer ServiceControl's.
        timeouts = query.Status switch
        {
            TimeoutStatusFilter.Failed => timeouts.Where(t => t.State == (byte)TimeoutState.Pending && failed.Contains(t.TimeoutId)),
            TimeoutStatusFilter.Pending => timeouts.Where(t => t.State == (byte)TimeoutState.Pending && (t.DueUtc == null || t.DueUtc >= cutoff) && !failed.Contains(t.TimeoutId)),
            TimeoutStatusFilter.Overdue => timeouts.Where(t => t.State == (byte)TimeoutState.Pending && t.DueUtc < cutoff && !failed.Contains(t.TimeoutId)),
            TimeoutStatusFilter.All => timeouts.Where(t => t.State != (byte)TimeoutState.Forgotten),
            _ => throw new ArgumentOutOfRangeException(nameof(query), query.Status, null)
        };

        if (query.Endpoint is not null)
        {
            timeouts = timeouts.Where(t => t.EndpointName == query.Endpoint);
        }

        if (query.SagaType is not null)
        {
            timeouts = timeouts.Where(t => t.SagaType == query.SagaType);
        }

        if (query.TimeoutType is not null)
        {
            timeouts = timeouts.Where(t => t.TimeoutType == query.TimeoutType);
        }

        var total = await timeouts.LongCountAsync(cancellationToken).ConfigureAwait(false);

        timeouts = Order(timeouts, query);

        var page = await timeouts
            .Skip((Math.Max(query.Page, 1) - 1) * query.PerPage)
            .Take(query.PerPage)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var pending = await LoadPendingOperations(db, page.Select(t => t.TimeoutId).ToList(), cancellationToken).ConfigureAwait(false);

        return new TimeoutPage([.. page.Select(t => ToSummary(t, pending.GetValueOrDefault(t.TimeoutId)))], total);
    }

    static IQueryable<TimeoutEntity> Order(IQueryable<TimeoutEntity> timeouts, TimeoutListQuery query)
    {
        var ordered = (query.Sort, query.Descending) switch
        {
            (TimeoutSortField.LastChanged, false) => timeouts.OrderBy(t => t.LastChangedUtc),
            (TimeoutSortField.LastChanged, true) => timeouts.OrderByDescending(t => t.LastChangedUtc),
            (TimeoutSortField.Endpoint, false) => timeouts.OrderBy(t => t.EndpointName),
            (TimeoutSortField.Endpoint, true) => timeouts.OrderByDescending(t => t.EndpointName),
            (TimeoutSortField.SagaType, false) => timeouts.OrderBy(t => t.SagaType),
            (TimeoutSortField.SagaType, true) => timeouts.OrderByDescending(t => t.SagaType),
            (TimeoutSortField.TimeoutType, false) => timeouts.OrderBy(t => t.TimeoutType),
            (TimeoutSortField.TimeoutType, true) => timeouts.OrderByDescending(t => t.TimeoutType),
            (TimeoutSortField.Due, false) => timeouts.OrderBy(t => t.DueUtc),
            (TimeoutSortField.Due, true) => timeouts.OrderByDescending(t => t.DueUtc),
            _ => throw new ArgumentOutOfRangeException(nameof(query), query.Sort, null)
        };

        // The ID makes the order total, so a page boundary never repeats or skips a timeout.
        return ordered.ThenBy(t => t.TimeoutId);
    }

    static async Task<Dictionary<string, TimeoutOperationInfo>> LoadPendingOperations(TimeoutsDbContext db, List<string> timeoutIds, CancellationToken cancellationToken)
    {
        if (timeoutIds.Count == 0)
        {
            return [];
        }

        var operations = await db.Operations.AsNoTracking()
            .Where(o => timeoutIds.Contains(o.TimeoutId) && o.Status == (byte)TimeoutOperationStatus.Pending)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return operations
            .GroupBy(o => o.TimeoutId)
            .ToDictionary(g => g.Key, g => ToInfo(g.OrderByDescending(o => o.CreatedUtc).First()));
    }

    static TimeoutSummary ToSummary(TimeoutEntity t, TimeoutOperationInfo? pending) => new()
    {
        TimeoutId = t.TimeoutId,
        Version = t.Version,
        State = (TimeoutState)t.State,
        EndpointName = t.EndpointName,
        SagaType = t.SagaType,
        SagaId = t.SagaId,
        TimeoutType = t.TimeoutType,
        DueUtc = t.DueUtc,
        RequestedUtc = t.RequestedUtc,
        LastChangedUtc = t.LastChangedUtc,
        ControlQueue = t.ControlQueue,
        ControlCommands = t.ControlCommands,
        PendingOperation = pending
    };

    static TimeoutOperationInfo ToInfo(TimeoutOperationEntity o) => new(
        o.OperationId, o.TimeoutId, (TimeoutOperationKind)o.Kind, o.ExpectedVersion, (TimeoutOperationStatus)o.Status, o.Reason, o.CreatedUtc, o.CompletedUtc);

    static TimeoutDetails ToDetails(TimeoutEntity t, TimeoutOperationInfo? pending) => new()
    {
        Summary = ToSummary(t, pending),
        CorrelationValue = t.CorrelationValue,
        Routing = t.Routing,
        MessageId = t.MessageId,
        Payload = t.Payload is null || t.PayloadContentType is null ? null : new TimeoutPayload(t.PayloadContentType, t.Payload)
    };

    public async Task<TimeoutDetails?> Get(string timeoutId, TimeSpan overdueGracePeriod, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var timeout = await db.Timeouts.AsNoTracking().FirstOrDefaultAsync(t => t.TimeoutId == timeoutId, cancellationToken).ConfigureAwait(false);

        if (timeout is null)
        {
            return null;
        }

        var pending = await LoadPendingOperations(db, [timeoutId], cancellationToken).ConfigureAwait(false);
        return ToDetails(timeout, pending.GetValueOrDefault(timeoutId));
    }

    public async Task<IReadOnlyList<TimeoutHistoryEntry>?> GetHistory(string timeoutId, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var entries = await db.History.AsNoTracking()
            .Where(h => h.TimeoutId == timeoutId)
            .OrderBy(h => h.SentUtc)
            .ThenBy(h => h.Version)
            .ThenBy(h => h.EventType)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (entries.Count == 0 && !await db.Timeouts.AnyAsync(t => t.TimeoutId == timeoutId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return [.. entries.Select(h => new TimeoutHistoryEntry((TimeoutEventType)h.EventType, h.Version, h.SentUtc, h.ReceivedUtc, h.DueUtc, h.OperationId, h.Reason, h.RequestedChange))];
    }

    public async Task<IReadOnlyList<TimeoutGroup>> GetGroups(TimeoutGroupBy by, DateTime nowUtc, TimeSpan overdueGracePeriod, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var cutoff = nowUtc - overdueGracePeriod;
        var pending = db.Timeouts.AsNoTracking().Where(t => t.State == (byte)TimeoutState.Pending);

        var groups = by switch
        {
            TimeoutGroupBy.Endpoint => await pending
                .GroupBy(t => t.EndpointName)
                .Select(g => new { g.Key, Overdue = g.Count(t => t.DueUtc < cutoff), Total = g.Count() })
                .OrderBy(g => g.Key)
                .ToListAsync(cancellationToken).ConfigureAwait(false),
            TimeoutGroupBy.SagaType => await pending
                .GroupBy(t => t.SagaType ?? string.Empty)
                .Select(g => new { g.Key, Overdue = g.Count(t => t.DueUtc < cutoff), Total = g.Count() })
                .OrderBy(g => g.Key)
                .ToListAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(by), by, null)
        };

        return [.. groups.Select(g => new TimeoutGroup(g.Key, g.Total - g.Overdue, g.Overdue))];
    }

    public async Task<EndpointProtocolInfo?> GetEndpointProtocol(string endpointName, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var instances = await db.EndpointInstances.AsNoTracking()
            .Where(i => i.EndpointName == endpointName)
            .Select(i => new { i.ProtocolMajor, i.ProtocolMinor, i.ControlCommands })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (instances.Count == 0)
        {
            return null;
        }

        var lowest = instances.OrderBy(i => i.ProtocolMajor).ThenBy(i => i.ProtocolMinor).First();
        return new EndpointProtocolInfo(endpointName, lowest.ProtocolMajor, lowest.ProtocolMinor, instances.Count, instances.All(i => i.ControlCommands));
    }

    // ---------------------------------------------------------------- operator requests

    public async Task<StartOperationResult> StartOperation(StartOperationRequest request, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        // One statement decides whether the request is allowed, so two requests for one timeout cannot both pass a separate check.
        var sql = dialect.Expand("""
            INSERT INTO $Operations ("OperationId", "TimeoutId", "Kind", "ExpectedVersion", "Status", "CreatedUtc")
            SELECT {0}, a."TimeoutId", {1}, {2}, 0, {3}
            FROM $Timeouts a
            WHERE a."TimeoutId" = {4} AND a."Version" = {2} AND a."State" = 0
              AND NOT EXISTS (SELECT 1 FROM $Operations o WHERE o."TimeoutId" = a."TimeoutId" AND o."Status" = 0 AND o."CreatedUtc" > {5})
            """);

        var inserted = await db.Database.ExecuteSqlRawAsync(
            sql,
            [request.OperationId, (byte)request.Kind, request.ExpectedVersion, request.NowUtc, request.TimeoutId, request.NowUtc - request.PendingOperationTimeout],
            cancellationToken).ConfigureAwait(false);

        var timeout = await db.Timeouts.AsNoTracking().FirstOrDefaultAsync(t => t.TimeoutId == request.TimeoutId, cancellationToken).ConfigureAwait(false);

        if (inserted == 1)
        {
            return new StartOperationResult(StartOperationOutcome.Started, ToDetails(timeout!, null), timeout!.Version);
        }

        if (timeout is null)
        {
            return new StartOperationResult(StartOperationOutcome.NotFound, null, null);
        }

        if (timeout.Version != request.ExpectedVersion)
        {
            return new StartOperationResult(StartOperationOutcome.VersionMismatch, null, timeout.Version);
        }

        if (timeout.State != (byte)TimeoutState.Pending)
        {
            return new StartOperationResult(StartOperationOutcome.NotPending, null, timeout.Version);
        }

        return new StartOperationResult(StartOperationOutcome.OperationPending, null, timeout.Version);
    }

    public async Task<TimeoutOperationInfo?> GetOperation(string operationId, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var operation = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.OperationId == operationId, cancellationToken).ConfigureAwait(false);
        return operation is null ? null : ToInfo(operation);
    }

    public async Task RejectOperation(string operationId, string reason, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        await db.Operations
            .Where(o => o.OperationId == operationId && o.Status == (byte)TimeoutOperationStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.Status, (byte)TimeoutOperationStatus.Rejected)
                .SetProperty(o => o.Reason, reason)
                .SetProperty(o => o.CompletedUtc, nowUtc), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> Forget(string timeoutId, long expectedVersion, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var changed = await db.Timeouts
            .Where(t => t.TimeoutId == timeoutId && t.Version == expectedVersion && t.State != (byte)TimeoutState.Forgotten)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, (byte)TimeoutState.Forgotten)
                .SetProperty(t => t.Rank, (byte)1)
                .SetProperty(t => t.LastChangedUtc, nowUtc)
                .SetProperty(t => t.TerminalUtc, nowUtc), cancellationToken)
            .ConfigureAwait(false);

        return changed == 1;
    }

    // ---------------------------------------------------------------- parking

    public async Task<int> Park(ParkedMessage message, ParkingLimits limits, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        db.Parked.Add(new ParkedMessageEntity
        {
            ReceivedUtc = message.ReceivedUtc,
            Reason = (byte)message.Reason,
            Protocol = message.Protocol,
            MessageType = message.MessageType,
            EndpointName = message.EndpointName,
            HostId = message.HostId,
            SentUtc = message.SentUtc,
            ProtocolMajor = message.ProtocolMajor,
            ProtocolMinor = message.ProtocolMinor,
            Headers = JsonSerializer.Serialize(message.Headers),
            Body = message.Body,
            Size = message.Body.Length
        });

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (message is { EndpointName: not null, HostId: not null, SentUtc: not null } && (message.ProtocolMajor > 0 || message.ProtocolMinor > 0))
        {
            await TrackInstance(message, cancellationToken).ConfigureAwait(false);
        }

        var dropped = await DropParkedOverAge(db, limits, nowUtc, cancellationToken).ConfigureAwait(false);
        await AddDropped(db, dropped, cancellationToken).ConfigureAwait(false);
        return dropped;
    }

    async Task TrackInstance(ParkedMessage message, CancellationToken cancellationToken)
    {
        var batch = new[]
        {
            new TimeoutEvent
            {
                EventType = TimeoutEventType.EndpointStarted,
                EndpointName = message.EndpointName!,
                HostId = message.HostId,
                SentUtc = message.SentUtc!.Value,
                ReceivedUtc = message.ReceivedUtc,
                ProtocolMajor = message.ProtocolMajor,
                ProtocolMinor = message.ProtocolMinor
            }
        };

        // The instance table is written by the same statements as an endpoint started event.
        await Ingest(batch, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> IngestParked(IReadOnlyCollection<long> seqs, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default)
    {
        if (seqs.Count == 0)
        {
            return true;
        }

        return await IngestWithRetry(events, seqs, cancellationToken).ConfigureAwait(false) is not null;
    }

    async Task<int> DropParkedOverAge(TimeoutsDbContext db, ParkingLimits limits, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var ageCutoff = nowUtc - limits.MaxAge;
        return await db.Parked.Where(p => p.ReceivedUtc < ageCutoff).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    // The byte budget is enforced by retention only, so a parked insert does not scan the whole table.
    async Task<int> DropParkedOverBudget(TimeoutsDbContext db, ParkingLimits limits, CancellationToken cancellationToken)
    {
        var dropped = 0;

        // The newest messages that fit stay. The newest message stays even when it alone is over the limit, so the last event is never the one dropped.
        var threshold = await db.Database.SqlQueryRaw<long?>(dialect.Expand("""
            SELECT MAX(x."Seq") AS "Value" FROM (
                SELECT p."Seq", SUM(CAST(p."Size" AS bigint)) OVER (ORDER BY p."Seq" DESC ROWS UNBOUNDED PRECEDING) AS "Cumulative"
                FROM $Parked p) x
            WHERE x."Cumulative" > {0} AND x."Seq" < (SELECT MAX("Seq") FROM $Parked)
            """), limits.MaxBytes).ToListAsync(cancellationToken).ConfigureAwait(false);

        if (threshold.Count == 1 && threshold[0] is > 0)
        {
            var seq = threshold[0]!.Value;
            dropped += await db.Parked.Where(p => p.Seq <= seq).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        return dropped;
    }

    async Task AddDropped(TimeoutsDbContext db, int dropped, CancellationToken cancellationToken)
    {
        if (dropped == 0)
        {
            return;
        }

        var updated = await db.ComponentState.Where(s => s.Key == ParkedDroppedKey)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Value, x => x.Value + dropped), cancellationToken)
            .ConfigureAwait(false);

        if (updated == 0)
        {
            try
            {
                db.ComponentState.Add(new ComponentStateEntity { Key = ParkedDroppedKey, Value = dropped });
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException e) when (e.InnerException is not null && dialect.IsDuplicateKey(e.InnerException))
            {
                db.ChangeTracker.Clear();
                await db.ComponentState.Where(s => s.Key == ParkedDroppedKey)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Value, x => x.Value + dropped), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    public async Task<ParkedSummary> GetSummary(CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var droppedTotal = await db.ComponentState.AsNoTracking().Where(s => s.Key == ParkedDroppedKey).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        var totals = await db.Parked.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.LongCount(), Bytes = g.Sum(p => (long)p.Size), Oldest = g.Min(p => p.ReceivedUtc) })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (totals is null)
        {
            return ParkedSummary.Empty with { DroppedTotal = droppedTotal };
        }

        var endpoints = await db.Parked.AsNoTracking()
            .GroupBy(p => new { p.EndpointName, p.Protocol })
            .Select(g => new { g.Key.EndpointName, g.Key.Protocol, Count = g.LongCount() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new ParkedSummary(
            totals.Count,
            totals.Bytes,
            droppedTotal,
            DateTime.SpecifyKind(totals.Oldest, DateTimeKind.Utc),
            [.. endpoints.Select(e => new ParkedEndpointSummary(e.EndpointName, e.Protocol, e.Count))]);
    }

    public async Task<IReadOnlyList<ParkedMessage>> Get(long afterSeq, int take, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();

        var rows = await db.Parked.AsNoTracking().Where(p => p.Seq > afterSeq).OrderBy(p => p.Seq).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return [.. rows.Select(p => new ParkedMessage
        {
            Seq = p.Seq,
            ReceivedUtc = p.ReceivedUtc,
            Reason = (ParkReason)p.Reason,
            Protocol = p.Protocol,
            MessageType = p.MessageType,
            EndpointName = p.EndpointName,
            HostId = p.HostId,
            SentUtc = p.SentUtc,
            ProtocolMajor = p.ProtocolMajor,
            ProtocolMinor = p.ProtocolMinor,
            Headers = JsonSerializer.Deserialize<Dictionary<string, string>>(p.Headers) ?? [],
            Body = p.Body
        })];
    }

    public async Task Remove(IReadOnlyCollection<long> seqs, CancellationToken cancellationToken = default)
    {
        if (seqs.Count == 0)
        {
            return;
        }

        await using var db = contextFactory.Create();
        var list = seqs.ToList();
        await db.Parked.Where(p => list.Contains(p.Seq)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- maintenance

    public async Task<bool> TryAcquireLease(string name, string owner, TimeSpan duration, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();
        var expires = nowUtc + duration;

        // Taking over an expired lease, or extending one this owner holds, is one guarded statement.
        var taken = await db.Leases
            .Where(l => l.Name == name && (l.ExpiresUtc < nowUtc || l.Owner == owner))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Owner, owner).SetProperty(l => l.ExpiresUtc, expires), cancellationToken)
            .ConfigureAwait(false);

        if (taken == 1)
        {
            return true;
        }

        try
        {
            db.Leases.Add(new LeaseEntity { Name = name, Owner = owner, ExpiresUtc = expires });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is not null && dialect.IsDuplicateKey(e.InnerException))
        {
            // Another host holds a live lease, or took it first.
            return false;
        }
    }

    public async Task ReleaseLease(string name, string owner, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();
        await db.Leases.Where(l => l.Name == name && l.Owner == owner).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<RetentionResult> RunRetention(RetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        await using var db = contextFactory.Create();
        var batch = policy.BatchSize;

        var history = await dialect.DeleteExpiredHistory(db, policy.NowUtc - policy.HistoryRetention, batch, cancellationToken).ConfigureAwait(false);

        var parked = await DropParkedOverAge(db, policy.Parking, policy.NowUtc, cancellationToken).ConfigureAwait(false);
        parked += await DropParkedOverBudget(db, policy.Parking, cancellationToken).ConfigureAwait(false);
        await AddDropped(db, parked, cancellationToken).ConfigureAwait(false);

        // After the drops, so a message that a limit dropped no longer holds anything back. A parked message that arrives after this read
        // is no different from one that arrives after the delete.
        var oldestParked = await OldestParkedUtc(db, cancellationToken).ConfigureAwait(false);

        var terminal = await Delete(db, "$Timeouts", "\"State\" <> 0 AND \"TerminalUtc\" < {0}", policy.CutoffWithParkedHold(policy.TerminalRetention, oldestParked), batch, cancellationToken).ConfigureAwait(false);
        var tombstones = await Delete(db, "$Tombstones", "\"CreatedUtc\" < {0}", policy.CutoffWithParkedHold(policy.TombstoneRetention, oldestParked), batch, cancellationToken).ConfigureAwait(false);
        var operations = await Delete(db, "$Operations", "\"CreatedUtc\" < {0}", policy.NowUtc - policy.OperationRetention, batch, cancellationToken).ConfigureAwait(false);
        var instances = await Delete(db, "$Instances", "\"LastReceivedUtc\" < {0}", policy.NowUtc - policy.InstanceRetention, batch, cancellationToken).ConfigureAwait(false);

        var more = history >= batch || terminal >= batch || tombstones >= batch || operations >= batch || instances >= batch;
        return new RetentionResult(history, terminal, tombstones, operations, instances, parked, more);
    }

    // The earlier of the receive time and the send time of the parked message that is oldest by that measure. The send time is the sender's clock,
    // which is why the policy bounds the result.
    static async Task<DateTime?> OldestParkedUtc(TimeoutsDbContext db, CancellationToken cancellationToken)
    {
        var oldest = await db.Parked.AsNoTracking()
            .Select(p => p.SentUtc < p.ReceivedUtc ? p.SentUtc : p.ReceivedUtc)
            .MinAsync(cancellationToken)
            .ConfigureAwait(false);

        return oldest is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;
    }

    async Task<int> Delete(TimeoutsDbContext db, string tableToken, string where, DateTime cutoff, int batch, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlRawAsync(dialect.Expand(dialect.DeleteBatch(tableToken, where)), [cutoff, batch], cancellationToken).ConfigureAwait(false);
}
