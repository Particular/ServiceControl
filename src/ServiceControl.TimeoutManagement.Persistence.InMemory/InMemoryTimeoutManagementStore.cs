namespace ServiceControl.TimeoutManagement.Persistence.InMemory;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Reference implementation of the storage rules. It applies a batch in the same phases as the relational
/// persisters, so the shared persistence tests hold every implementation to one behavior. Not for production.
/// </summary>
public sealed class InMemoryTimeoutManagementStore : ITimeoutManagementStore, IParkedMessageStore, ITimeoutMaintenanceStore
{
    sealed class Row
    {
        public required string TimeoutId;
        public long Version;
        public int Rank;
        public TimeoutState State;
        public required string EndpointName;
        public string? SagaType;
        public string? SagaId;
        public string? TimeoutType;
        public DateTime? DueUtc;
        public DateTime? RequestedUtc;
        public DateTime LastChangedUtc;
        public DateTime? TerminalUtc;
        public string? ControlQueue;
        public bool ControlCommands = true;
        public string? Routing;
        public string? MessageId;
        public string? CorrelationValue;
        public TimeoutPayload? Payload;
        public long? DetailsVersion;
    }

    sealed record HistoryRow(string TimeoutId, long Version, TimeoutEventType EventType, string OperationKey, DateTime SentUtc, DateTime ReceivedUtc, DateTime? DueUtc, string? OperationId, string? Reason, string? RequestedChange);

    sealed class Instance
    {
        public int Major;
        public int Minor;
        public bool ControlCommands = true;
        public DateTime LastSentUtc;
        public DateTime LastReceivedUtc;
    }

    sealed class OperationRow
    {
        public required string OperationId;
        public required string TimeoutId;
        public TimeoutOperationKind Kind;
        public long ExpectedVersion;
        public TimeoutOperationStatus Status;
        public string? Reason;
        public DateTime CreatedUtc;
        public DateTime? CompletedUtc;
    }

    readonly object gate = new();
    readonly Dictionary<string, Row> rows = [];
    readonly List<HistoryRow> history = [];
    readonly HashSet<(string, long, TimeoutEventType, string)> historyKeys = [];
    readonly Dictionary<(string Endpoint, string Saga), DateTime> tombstones = [];
    readonly Dictionary<string, OperationRow> operations = [];
    readonly Dictionary<(string Endpoint, string Host), Instance> instances = [];
    readonly List<ParkedMessage> parked = [];
    readonly Dictionary<string, (string Owner, DateTime ExpiresUtc)> leases = [];
    long nextParkedSeq;
    long parkedDropped;

    public Task<IngestResult> Ingest(IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var stateChanges = 0;
            var historyAppended = 0;
            var operationsCompleted = 0;

            // Tombstones that exist before the batch decide which requests are late.
            var tombstoned = tombstones.Keys.ToHashSet();

            foreach (var instance in events
                .Select((e, index) => (e, index))
                .Where(x => x.e.HostId is not null)
                .GroupBy(x => (x.e.EndpointName, x.e.HostId!)))
            {
                var latest = instance.OrderByDescending(x => x.e.SentUtc).ThenByDescending(x => x.index).First().e;
                TrackInstance(latest.EndpointName, latest.HostId!, latest.ProtocolMajor, latest.ProtocolMinor, latest.SentUtc, instance.Max(x => x.e.ReceivedUtc), latest.ControlCommands);
            }

            var stateEvents = events
                .Select((e, index) => (e, index))
                .Where(x => x.e.TimeoutId is not null && TimeoutEventRules.ChangesState(x.e.EventType) && x.e.EventType != TimeoutEventType.SagaCompleted)
                .Where(x => !(TimeoutEventRules.CarriesDetails(x.e.EventType) && x.e.SagaId is not null && tombstoned.Contains((x.e.EndpointName, x.e.SagaId))))
                .ToList();

            foreach (var group in stateEvents.GroupBy(x => x.e.TimeoutId!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var winner = group.OrderByDescending(x => x.e.Version).ThenByDescending(x => x.e.Rank).ThenBy(x => x.index).First().e;
                var carriers = group.Where(x => TimeoutEventRules.CarriesDetails(x.e.EventType)).ToList();
                var carrier = carriers.Count == 0 ? null : carriers.OrderByDescending(x => x.e.Version).ThenBy(x => x.index).First().e;
                var requestedUtc = group.Where(x => x.e.EventType == TimeoutEventType.Requested).Select(x => (DateTime?)x.e.SentUtc).Min();

                if (!rows.TryGetValue(group.Key, out var row))
                {
                    row = new Row
                    {
                        TimeoutId = group.Key,
                        Version = winner.Version,
                        Rank = winner.Rank,
                        State = TimeoutEventRules.StateFor(winner.EventType),
                        EndpointName = winner.EndpointName,
                        SagaType = winner.SagaType,
                        SagaId = winner.SagaId,
                        ControlQueue = winner.ControlQueue,
                        ControlCommands = winner.ControlCommands,
                        Routing = winner.Routing,
                        LastChangedUtc = winner.SentUtc,
                        TerminalUtc = winner.Rank == 1 ? winner.ReceivedUtc : null
                    };
                    rows[group.Key] = row;
                    stateChanges++;
                }
                else if (TimeoutEventRules.IsNewer(winner.Version, winner.Rank, row.Version, row.Rank))
                {
                    row.Version = winner.Version;
                    row.Rank = winner.Rank;
                    row.State = TimeoutEventRules.StateFor(winner.EventType);
                    row.LastChangedUtc = winner.SentUtc;
                    row.TerminalUtc = winner.Rank == 1 ? winner.ReceivedUtc : null;
                    row.SagaType ??= winner.SagaType;
                    row.SagaId ??= winner.SagaId;
                    row.ControlQueue = winner.ControlQueue ?? row.ControlQueue;
                    row.ControlCommands = winner.ControlCommands;
                    row.Routing = winner.Routing ?? row.Routing;
                    stateChanges++;
                }

                row.RequestedUtc ??= requestedUtc;
                row.CorrelationValue ??= group.Where(x => x.e.EventType == TimeoutEventType.Requested).OrderBy(x => x.e.SentUtc).ThenBy(x => x.index).Select(x => x.e.CorrelationValue).FirstOrDefault(v => v is not null);

                if (carrier is not null && (row.DetailsVersion is null || carrier.Version > row.DetailsVersion))
                {
                    row.DetailsVersion = carrier.Version;
                    row.TimeoutType = carrier.TimeoutType;
                    row.DueUtc = carrier.DueUtc;
                    row.MessageId = carrier.TimeoutMessageId;
                    row.Payload = carrier.Payload;
                }
            }

            // Saga completion comes after the requests of the batch, so a request that travels with its
            // completion still ends as a completed timeout.
            foreach (var e in events.Where(e => e.EventType == TimeoutEventType.SagaCompleted && e.SagaId is not null))
            {
                tombstones.TryAdd((e.EndpointName, e.SagaId!), e.ReceivedUtc);

                foreach (var row in rows.Values.Where(r => r.State == TimeoutState.Pending && r.EndpointName == e.EndpointName && r.SagaId == e.SagaId).ToList())
                {
                    row.State = TimeoutState.SagaCompleted;
                    row.Rank = 1;
                    row.LastChangedUtc = e.SentUtc;
                    row.TerminalUtc = e.ReceivedUtc;
                    stateChanges++;
                    historyAppended += AppendHistory(row.TimeoutId, row.Version, TimeoutEventType.SagaCompleted, null, e.SentUtc, e.ReceivedUtc, null, null, null) ? 1 : 0;
                }
            }

            foreach (var e in events.Where(e => e.TimeoutId is not null && e.EventType is not TimeoutEventType.SagaCompleted and not TimeoutEventType.EndpointStarted))
            {
                historyAppended += AppendHistory(e.TimeoutId!, e.Version, e.EventType, e.OperationId, e.SentUtc, e.ReceivedUtc, e.DueUtc, e.Reason ?? e.RequestedChange, e.RequestedChange) ? 1 : 0;
            }

            foreach (var e in events.Where(e => e.OperationId is not null))
            {
                if (!operations.TryGetValue(e.OperationId!, out var operation) || operation.Status != TimeoutOperationStatus.Pending)
                {
                    continue;
                }

                if (e.EventType == TimeoutEventType.ChangeRejected)
                {
                    operation.Status = TimeoutOperationStatus.Rejected;
                    operation.Reason = e.Reason;
                }
                else if (TimeoutEventRules.ChangesState(e.EventType))
                {
                    operation.Status = TimeoutOperationStatus.Succeeded;
                }
                else
                {
                    continue;
                }

                operation.CompletedUtc = e.ReceivedUtc;
                operationsCompleted++;
            }

            return Task.FromResult(new IngestResult(events.Count, stateChanges, historyAppended, operationsCompleted));
        }
    }

    bool AppendHistory(string timeoutId, long version, TimeoutEventType type, string? operationId, DateTime sentUtc, DateTime receivedUtc, DateTime? dueUtc, string? reason, string? requestedChange)
    {
        var operationKey = TimeoutEventRules.OperationKey(operationId);
        if (!historyKeys.Add((timeoutId, version, type, operationKey)))
        {
            return false;
        }

        history.Add(new HistoryRow(timeoutId, version, type, operationKey, sentUtc, receivedUtc, dueUtc, operationId, type == TimeoutEventType.ChangeRejected ? reason : null, requestedChange));
        return true;
    }

    void TrackInstance(string endpoint, string host, int major, int minor, DateTime sentUtc, DateTime receivedUtc, bool controlCommands = true)
    {
        if (major == 0 && minor == 0)
        {
            return;
        }

        if (!instances.TryGetValue((endpoint, host), out var instance))
        {
            instances[(endpoint, host)] = new Instance { Major = major, Minor = minor, ControlCommands = controlCommands, LastSentUtc = sentUtc, LastReceivedUtc = receivedUtc };
            return;
        }

        if (sentUtc > instance.LastSentUtc)
        {
            instance.Major = major;
            instance.Minor = minor;
            instance.ControlCommands = controlCommands;
            instance.LastSentUtc = sentUtc;
        }

        if (receivedUtc > instance.LastReceivedUtc)
        {
            instance.LastReceivedUtc = receivedUtc;
        }
    }

    public Task<TimeoutPage> List(TimeoutListQuery query, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var failed = query.FailedTimeoutIds.ToHashSet(StringComparer.Ordinal);
            var cutoff = query.NowUtc - query.OverdueGracePeriod;

            IEnumerable<Row> q = rows.Values;
            q = query.Status switch
            {
                TimeoutStatusFilter.Failed => q.Where(r => r.State == TimeoutState.Pending && failed.Contains(r.TimeoutId)),
                TimeoutStatusFilter.Pending => q.Where(r => r.State == TimeoutState.Pending && !failed.Contains(r.TimeoutId) && (r.DueUtc is null || r.DueUtc >= cutoff)),
                TimeoutStatusFilter.Overdue => q.Where(r => r.State == TimeoutState.Pending && !failed.Contains(r.TimeoutId) && r.DueUtc < cutoff),
                TimeoutStatusFilter.All => q.Where(r => r.State != TimeoutState.Forgotten),
                _ => throw new ArgumentOutOfRangeException(nameof(query), query.Status, null)
            };

            if (query.Endpoint is not null)
            {
                q = q.Where(r => r.EndpointName == query.Endpoint);
            }

            if (query.SagaType is not null)
            {
                q = q.Where(r => r.SagaType == query.SagaType);
            }

            if (query.TimeoutType is not null)
            {
                q = q.Where(r => r.TimeoutType == query.TimeoutType);
            }

            var list = q.ToList();
            Func<Row, object?> key = query.Sort switch
            {
                TimeoutSortField.LastChanged => r => r.LastChangedUtc,
                TimeoutSortField.Endpoint => r => r.EndpointName,
                TimeoutSortField.SagaType => r => r.SagaType,
                TimeoutSortField.TimeoutType => r => r.TimeoutType,
                TimeoutSortField.Due => r => r.DueUtc,
                _ => throw new ArgumentOutOfRangeException(nameof(query), query.Sort, null)
            };

            var ordered = query.Descending
                ? list.OrderByDescending(key).ThenBy(r => r.TimeoutId, StringComparer.Ordinal)
                : list.OrderBy(key).ThenBy(r => r.TimeoutId, StringComparer.Ordinal);

            var page = ordered.Skip((query.Page - 1) * query.PerPage).Take(query.PerPage).Select(ToSummary).ToList();
            return Task.FromResult(new TimeoutPage(page, list.Count));
        }
    }

    TimeoutSummary ToSummary(Row r) => new()
    {
        TimeoutId = r.TimeoutId,
        Version = r.Version,
        State = r.State,
        EndpointName = r.EndpointName,
        SagaType = r.SagaType,
        SagaId = r.SagaId,
        TimeoutType = r.TimeoutType,
        DueUtc = r.DueUtc,
        RequestedUtc = r.RequestedUtc,
        LastChangedUtc = r.LastChangedUtc,
        ControlQueue = r.ControlQueue,
        ControlCommands = r.ControlCommands,
        PendingOperation = operations.Values
            .Where(o => o.TimeoutId == r.TimeoutId && o.Status == TimeoutOperationStatus.Pending)
            .OrderByDescending(o => o.CreatedUtc)
            .Select(ToInfo)
            .FirstOrDefault()
    };

    static TimeoutOperationInfo ToInfo(OperationRow o) =>
        new(o.OperationId, o.TimeoutId, o.Kind, o.ExpectedVersion, o.Status, o.Reason, o.CreatedUtc, o.CompletedUtc);

    public Task<TimeoutDetails?> Get(string timeoutId, TimeSpan overdueGracePeriod, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            return Task.FromResult(rows.TryGetValue(timeoutId, out var r) ? ToDetails(r) : null);
        }
    }

    TimeoutDetails ToDetails(Row r) => new()
    {
        Summary = ToSummary(r),
        CorrelationValue = r.CorrelationValue,
        Routing = r.Routing,
        MessageId = r.MessageId,
        Payload = r.Payload
    };

    public Task<IReadOnlyList<TimeoutHistoryEntry>?> GetHistory(string timeoutId, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!rows.ContainsKey(timeoutId) && !history.Any(h => h.TimeoutId == timeoutId))
            {
                return Task.FromResult<IReadOnlyList<TimeoutHistoryEntry>?>(null);
            }

            IReadOnlyList<TimeoutHistoryEntry> entries = history
                .Where(h => h.TimeoutId == timeoutId)
                .OrderBy(h => h.SentUtc)
                .ThenBy(h => h.Version)
                .ThenBy(h => h.EventType)
                .Select(h => new TimeoutHistoryEntry(h.EventType, h.Version, h.SentUtc, h.ReceivedUtc, h.DueUtc, h.OperationId, h.Reason, h.RequestedChange))
                .ToList();
            return Task.FromResult<IReadOnlyList<TimeoutHistoryEntry>?>(entries);
        }
    }

    public Task<IReadOnlyList<TimeoutGroup>> GetGroups(TimeoutGroupBy by, DateTime nowUtc, TimeSpan overdueGracePeriod, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var cutoff = nowUtc - overdueGracePeriod;
            IReadOnlyList<TimeoutGroup> groups = rows.Values
                .Where(r => r.State == TimeoutState.Pending)
                .GroupBy(r => by == TimeoutGroupBy.Endpoint ? r.EndpointName : r.SagaType ?? string.Empty)
                .Select(g => new TimeoutGroup(g.Key, g.Count(r => r.DueUtc is null || r.DueUtc >= cutoff), g.Count(r => r.DueUtc < cutoff)))
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(groups);
        }
    }

    public Task<StartOperationResult> StartOperation(StartOperationRequest request, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!rows.TryGetValue(request.TimeoutId, out var row))
            {
                return Task.FromResult(new StartOperationResult(StartOperationOutcome.NotFound, null, null));
            }

            if (row.Version != request.ExpectedVersion)
            {
                return Task.FromResult(new StartOperationResult(StartOperationOutcome.VersionMismatch, null, row.Version));
            }

            if (row.State != TimeoutState.Pending)
            {
                return Task.FromResult(new StartOperationResult(StartOperationOutcome.NotPending, null, row.Version));
            }

            var cutoff = request.NowUtc - request.PendingOperationTimeout;
            if (operations.Values.Any(o => o.TimeoutId == request.TimeoutId && o.Status == TimeoutOperationStatus.Pending && o.CreatedUtc > cutoff))
            {
                return Task.FromResult(new StartOperationResult(StartOperationOutcome.OperationPending, null, row.Version));
            }

            operations[request.OperationId] = new OperationRow
            {
                OperationId = request.OperationId,
                TimeoutId = request.TimeoutId,
                Kind = request.Kind,
                ExpectedVersion = request.ExpectedVersion,
                Status = TimeoutOperationStatus.Pending,
                CreatedUtc = request.NowUtc
            };

            return Task.FromResult(new StartOperationResult(StartOperationOutcome.Started, ToDetails(row), row.Version));
        }
    }

    public Task<TimeoutOperationInfo?> GetOperation(string operationId, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            return Task.FromResult(operations.TryGetValue(operationId, out var o) ? ToInfo(o) : null);
        }
    }

    public Task RejectOperation(string operationId, string reason, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (operations.TryGetValue(operationId, out var o) && o.Status == TimeoutOperationStatus.Pending)
            {
                o.Status = TimeoutOperationStatus.Rejected;
                o.Reason = reason;
                o.CompletedUtc = nowUtc;
            }

            return Task.CompletedTask;
        }
    }

    public Task<bool> Forget(string timeoutId, long expectedVersion, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!rows.TryGetValue(timeoutId, out var row) || row.Version != expectedVersion || row.State == TimeoutState.Forgotten)
            {
                return Task.FromResult(false);
            }

            row.State = TimeoutState.Forgotten;
            row.Rank = 1;
            row.LastChangedUtc = nowUtc;
            row.TerminalUtc = nowUtc;
            return Task.FromResult(true);
        }
    }

    public Task<EndpointProtocolInfo?> GetEndpointProtocol(string endpointName, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var known = instances.Where(i => i.Key.Endpoint == endpointName).Select(i => i.Value).ToList();
            if (known.Count == 0)
            {
                return Task.FromResult<EndpointProtocolInfo?>(null);
            }

            var lowest = known.OrderBy(i => i.Major).ThenBy(i => i.Minor).First();
            return Task.FromResult<EndpointProtocolInfo?>(new EndpointProtocolInfo(endpointName, lowest.Major, lowest.Minor, known.Count, known.All(i => i.ControlCommands)));
        }
    }

    public Task<int> Park(ParkedMessage message, ParkingLimits limits, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            parked.Add(message with { Seq = ++nextParkedSeq });

            if (message is { EndpointName: not null, HostId: not null, SentUtc: not null })
            {
                TrackInstance(message.EndpointName, message.HostId, message.ProtocolMajor, message.ProtocolMinor, message.SentUtc.Value, message.ReceivedUtc);
            }

            return Task.FromResult(DropParkedOverAge(limits, nowUtc));
        }
    }

    int DropParkedOverAge(ParkingLimits limits, DateTime nowUtc)
    {
        var dropped = parked.RemoveAll(p => p.ReceivedUtc < nowUtc - limits.MaxAge);
        parkedDropped += dropped;
        return dropped;
    }

    int DropParkedOverBudget(ParkingLimits limits)
    {
        var dropped = 0;

        while (parked.Count > 1 && parked.Sum(p => (long)p.Size) > limits.MaxBytes)
        {
            parked.RemoveAt(0);
            dropped++;
        }

        parkedDropped += dropped;
        return dropped;
    }

    public Task<ParkedSummary> GetSummary(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (parked.Count == 0)
            {
                return Task.FromResult(ParkedSummary.Empty with { DroppedTotal = parkedDropped });
            }

            var endpoints = parked
                .GroupBy(p => (p.EndpointName, p.Protocol))
                .Select(g => new ParkedEndpointSummary(g.Key.EndpointName, g.Key.Protocol, g.Count()))
                .ToList();
            return Task.FromResult(new ParkedSummary(parked.Count, parked.Sum(p => (long)p.Size), parkedDropped, parked.Min(p => p.ReceivedUtc), endpoints));
        }
    }

    public Task<IReadOnlyList<ParkedMessage>> Get(long afterSeq, int take, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            IReadOnlyList<ParkedMessage> result = parked.Where(p => p.Seq > afterSeq).OrderBy(p => p.Seq).Take(take).ToList();
            return Task.FromResult(result);
        }
    }

    public Task Remove(IReadOnlyCollection<long> seqs, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            parked.RemoveAll(p => seqs.Contains(p.Seq));
            return Task.CompletedTask;
        }
    }

    public Task<bool> IngestParked(IReadOnlyCollection<long> seqs, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!seqs.All(seq => parked.Any(p => p.Seq == seq)))
            {
                return Task.FromResult(false);
            }

            parked.RemoveAll(p => seqs.Contains(p.Seq));
            _ = Ingest(events, cancellationToken);
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryAcquireLease(string name, string owner, TimeSpan duration, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (leases.TryGetValue(name, out var lease) && lease.ExpiresUtc > nowUtc && lease.Owner != owner)
            {
                return Task.FromResult(false);
            }

            leases[name] = (owner, nowUtc + duration);
            return Task.FromResult(true);
        }
    }

    public Task ReleaseLease(string name, string owner, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (leases.TryGetValue(name, out var lease) && lease.Owner == owner)
            {
                leases.Remove(name);
            }

            return Task.CompletedTask;
        }
    }

    public Task<RetentionResult> RunRetention(RetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var historyCutoff = policy.NowUtc - policy.HistoryRetention;
            var oldHistory = history.Where(h => h.ReceivedUtc < historyCutoff).Take(policy.BatchSize).ToList();
            foreach (var h in oldHistory)
            {
                history.Remove(h);
                historyKeys.Remove((h.TimeoutId, h.Version, h.EventType, h.OperationKey));
            }

            var dropped = DropParkedOverAge(policy.Parking, policy.NowUtc) + DropParkedOverBudget(policy.Parking);

            // A finished timeout or a tombstone stays while a parked message is as old as it, by the earlier of receive and send time.
            DateTime? oldestParked = parked.Count == 0 ? null : parked.Min(p => p.SentUtc < p.ReceivedUtc ? p.SentUtc.Value : p.ReceivedUtc);

            var terminalCutoff = policy.CutoffWithParkedHold(policy.TerminalRetention, oldestParked);
            var oldRows = rows.Values.Where(r => r.State != TimeoutState.Pending && r.TerminalUtc < terminalCutoff).Take(policy.BatchSize).ToList();
            foreach (var r in oldRows)
            {
                rows.Remove(r.TimeoutId);
            }

            var tombstoneCutoff = policy.CutoffWithParkedHold(policy.TombstoneRetention, oldestParked);
            var oldTombstones = tombstones.Where(t => t.Value < tombstoneCutoff).Select(t => t.Key).Take(policy.BatchSize).ToList();
            foreach (var t in oldTombstones)
            {
                tombstones.Remove(t);
            }

            var operationCutoff = policy.NowUtc - policy.OperationRetention;
            var oldOperations = operations.Values.Where(o => o.CreatedUtc < operationCutoff).Take(policy.BatchSize).ToList();
            foreach (var o in oldOperations)
            {
                operations.Remove(o.OperationId);
            }

            var instanceCutoff = policy.NowUtc - policy.InstanceRetention;
            var oldInstances = instances.Where(i => i.Value.LastReceivedUtc < instanceCutoff).Select(i => i.Key).Take(policy.BatchSize).ToList();
            foreach (var i in oldInstances)
            {
                instances.Remove(i);
            }

            var more = oldHistory.Count == policy.BatchSize || oldRows.Count == policy.BatchSize || oldTombstones.Count == policy.BatchSize
                || oldOperations.Count == policy.BatchSize || oldInstances.Count == policy.BatchSize;
            return Task.FromResult(new RetentionResult(oldHistory.Count, oldRows.Count, oldTombstones.Count, oldOperations.Count, oldInstances.Count, dropped, more));
        }
    }
}
