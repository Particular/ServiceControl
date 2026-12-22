namespace ServiceControl.TimeoutManagement.Persistence;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Storage of the timeout component. Every method owns its unit of work and commits before it returns.
/// The set of operations is what a persister has to offer: a relational store implements them with set-based
/// statements and a document store with patches, so no member exposes a query language or a transaction.
/// </summary>
public interface ITimeoutManagementStore
{
    /// <summary>
    /// Applies a batch of events atomically: version and rank ordering, idempotent history, saga tombstones,
    /// operation matching and endpoint instance tracking. Events may repeat and arrive in any order.
    /// </summary>
    Task<IngestResult> Ingest(IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default);

    Task<TimeoutPage> List(TimeoutListQuery query, CancellationToken cancellationToken = default);

    Task<TimeoutDetails?> Get(string timeoutId, TimeSpan overdueGracePeriod, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// <summary>Null when the timeout is unknown.</summary>
    Task<IReadOnlyList<TimeoutHistoryEntry>?> GetHistory(string timeoutId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TimeoutGroup>> GetGroups(TimeoutGroupBy by, DateTime nowUtc, TimeSpan overdueGracePeriod, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records an operator request when the stored version matches. The record is what the outcome event
    /// is matched to, so it exists before the command leaves.
    /// </summary>
    Task<StartOperationResult> StartOperation(StartOperationRequest request, CancellationToken cancellationToken = default);

    Task<TimeoutOperationInfo?> GetOperation(string operationId, CancellationToken cancellationToken = default);

    /// <summary>Marks a pending operation as rejected, for example when the command could not be dispatched.</summary>
    Task RejectOperation(string operationId, string reason, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically marks a timeout forgotten when its version matches and it is not already forgotten.
    /// Returns whether the row changed. A later event with a higher version shows the timeout again.
    /// </summary>
    Task<bool> Forget(string timeoutId, long expectedVersion, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// <summary>The lowest protocol version of the instances of an endpoint, or null when no instance is known.</summary>
    Task<EndpointProtocolInfo?> GetEndpointProtocol(string endpointName, CancellationToken cancellationToken = default);
}

/// <summary>Messages the component does not understand yet. Parked messages are replayed after an upgrade.</summary>
public interface IParkedMessageStore
{
    /// <summary>
    /// Stores the message and drops the messages older than <see cref="ParkingLimits.MaxAge"/>. The byte budget
    /// <see cref="ParkingLimits.MaxBytes"/> is enforced by <see cref="ITimeoutMaintenanceStore.RunRetention"/>.
    /// Also records the protocol version of the sending instance when the message names one.
    /// Returns the number of messages dropped for age.
    /// </summary>
    Task<int> Park(ParkedMessage message, ParkingLimits limits, DateTime nowUtc, CancellationToken cancellationToken = default);

    Task<ParkedSummary> GetSummary(CancellationToken cancellationToken = default);

    /// <summary>The oldest messages with a sequence number above <paramref name="afterSeq"/>, in the order received.</summary>
    Task<IReadOnlyList<ParkedMessage>> Get(long afterSeq, int take, CancellationToken cancellationToken = default);

    Task Remove(IReadOnlyCollection<long> seqs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies <paramref name="events"/>, the parsed form of the parked messages <paramref name="seqs"/>, and removes those messages, in one
    /// transaction. Returns false and applies nothing when one of the messages is no longer parked, because a limit dropped it or another host
    /// replayed it, and then the caller reads the page again, so a message that retention dropped is never applied.
    /// </summary>
    Task<bool> IngestParked(IReadOnlyCollection<long> seqs, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default);
}

/// <summary>Retention and leases. Several hosts share one store, so a job claims a lease before it runs.</summary>
public interface ITimeoutMaintenanceStore
{
    /// <summary>Claims the named lease when it is free or expired. The claim is an insert-if-absent or a guarded takeover.</summary>
    Task<bool> TryAcquireLease(string name, string owner, TimeSpan duration, DateTime nowUtc, CancellationToken cancellationToken = default);

    Task ReleaseLease(string name, string owner, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes one bounded batch of expired data. <see cref="RetentionResult.MoreWork"/> tells the caller to run again.
    /// Finished timeouts and saga tombstones are kept while a parked message could still need them, see <see cref="RetentionPolicy"/>.
    /// </summary>
    Task<RetentionResult> RunRetention(RetentionPolicy policy, CancellationToken cancellationToken = default);
}
