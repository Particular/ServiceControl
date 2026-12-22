namespace ServiceControl.TimeoutManagement.Persistence;

using System;
using System.Collections.Generic;

/// <summary>The kind of timeout event an endpoint reports. The numeric values are stored.</summary>
public enum TimeoutEventType : byte
{
    Requested = 0,
    Rescheduled = 1,
    Canceled = 2,
    Triggered = 3,
    ChangeRejected = 4,
    SagaCompleted = 5,
    EndpointStarted = 6
}

/// <summary>The state of a stored timeout. The numeric values are stored.</summary>
public enum TimeoutState : byte
{
    Pending = 0,
    Canceled = 1,
    Triggered = 2,
    SagaCompleted = 3,
    Forgotten = 4
}

public enum TimeoutOperationKind : byte
{
    Reschedule = 0,
    Cancel = 1,
    Trigger = 2
}

public enum TimeoutOperationStatus : byte
{
    Pending = 0,
    Succeeded = 1,
    Rejected = 2
}

public sealed record TimeoutPayload(string ContentType, byte[] Bytes);

/// <summary>
/// One timeout event after the protocol checks. Persisters apply it with the rules in <see cref="TimeoutEventRules"/>.
/// </summary>
public sealed record TimeoutEvent
{
    public required TimeoutEventType EventType { get; init; }

    /// <summary>Null for saga completed and endpoint started events.</summary>
    public string? TimeoutId { get; init; }

    public long Version { get; init; }

    public required string EndpointName { get; init; }

    public string? HostId { get; init; }

    public string? SagaType { get; init; }

    public string? SagaId { get; init; }

    public required DateTime SentUtc { get; init; }

    public string? ControlQueue { get; init; }

    /// <summary>False when the endpoint reported that it cannot take control commands. Absent on the wire means true.</summary>
    public bool ControlCommands { get; init; } = true;

    public string? Routing { get; init; }

    public string? OperationId { get; init; }

    public string? TimeoutType { get; init; }

    public DateTime? DueUtc { get; init; }

    public string? TimeoutMessageId { get; init; }

    public string? CorrelationValue { get; init; }

    public TimeoutPayload? Payload { get; init; }

    public string? Reason { get; init; }

    public string? RequestedChange { get; init; }

    public int ProtocolMajor { get; init; }

    public int ProtocolMinor { get; init; }

    /// <summary>When ServiceControl received the event. Retention counts from here, so endpoint clocks do not matter.</summary>
    public required DateTime ReceivedUtc { get; init; }

    public int Rank => TimeoutEventRules.RankOf(EventType);
}

/// <summary>The ordering and idempotency rules every persister applies. See the shared contracts, section 2.</summary>
public static class TimeoutEventRules
{
    public static int RankOf(TimeoutEventType eventType) => eventType switch
    {
        TimeoutEventType.Requested or TimeoutEventType.Rescheduled => 0,
        TimeoutEventType.Canceled or TimeoutEventType.Triggered or TimeoutEventType.SagaCompleted => 1,
        TimeoutEventType.ChangeRejected or TimeoutEventType.EndpointStarted => 0,
        _ => throw new ArgumentOutOfRangeException(nameof(eventType), eventType, null)
    };

    /// <summary>Whether the event type changes the state of a timeout. Change rejections and endpoint starts never do.</summary>
    public static bool ChangesState(TimeoutEventType eventType) =>
        eventType is TimeoutEventType.Requested or TimeoutEventType.Rescheduled or TimeoutEventType.Canceled or TimeoutEventType.Triggered or TimeoutEventType.SagaCompleted;

    public static bool CarriesDetails(TimeoutEventType eventType) =>
        eventType is TimeoutEventType.Requested or TimeoutEventType.Rescheduled;

    public static bool IsNewer(long version, int rank, long storedVersion, int storedRank) =>
        version > storedVersion || (version == storedVersion && rank > storedRank);

    public static TimeoutState StateFor(TimeoutEventType eventType) => eventType switch
    {
        TimeoutEventType.Canceled => TimeoutState.Canceled,
        TimeoutEventType.Triggered => TimeoutState.Triggered,
        TimeoutEventType.SagaCompleted => TimeoutState.SagaCompleted,
        TimeoutEventType.Requested or TimeoutEventType.Rescheduled or TimeoutEventType.ChangeRejected or TimeoutEventType.EndpointStarted => TimeoutState.Pending,
        _ => throw new ArgumentOutOfRangeException(nameof(eventType), eventType, null)
    };

    /// <summary>The history key part that tells two operator requests for the same version apart.</summary>
    public static string OperationKey(string? operationId) => operationId ?? string.Empty;
}

public sealed record IngestResult(int Events, int StateChanges, int HistoryAppended, int OperationsCompleted);

public sealed record TimeoutSummary
{
    public required string TimeoutId { get; init; }
    public required long Version { get; init; }
    public required TimeoutState State { get; init; }
    public required string EndpointName { get; init; }
    public string? SagaType { get; init; }
    public string? SagaId { get; init; }
    public string? TimeoutType { get; init; }
    public DateTime? DueUtc { get; init; }
    public DateTime? RequestedUtc { get; init; }
    public required DateTime LastChangedUtc { get; init; }
    public string? ControlQueue { get; init; }
    public bool ControlCommands { get; init; } = true;
    public TimeoutOperationInfo? PendingOperation { get; init; }
}

public sealed record TimeoutDetails
{
    public required TimeoutSummary Summary { get; init; }
    public string? CorrelationValue { get; init; }
    public string? Routing { get; init; }
    public string? MessageId { get; init; }
    public TimeoutPayload? Payload { get; init; }
}

public sealed record TimeoutHistoryEntry(
    TimeoutEventType EventType,
    long Version,
    DateTime SentUtc,
    DateTime ReceivedUtc,
    DateTime? DueUtc,
    string? OperationId,
    string? Reason,
    string? RequestedChange);

public sealed record TimeoutOperationInfo(
    string OperationId,
    string TimeoutId,
    TimeoutOperationKind Kind,
    long ExpectedVersion,
    TimeoutOperationStatus Status,
    string? Reason,
    DateTime CreatedUtc,
    DateTime? CompletedUtc);

public sealed record TimeoutGroup(string Key, int Pending, int Overdue)
{
    public int Total => Pending + Overdue;
}

public enum TimeoutGroupBy
{
    Endpoint,
    SagaType
}

public enum TimeoutStatusFilter
{
    Pending,
    Overdue,
    Failed,
    All
}

public enum TimeoutSortField
{
    Due,
    LastChanged,
    Endpoint,
    SagaType,
    TimeoutType
}

public sealed record TimeoutListQuery
{
    public TimeoutStatusFilter Status { get; init; } = TimeoutStatusFilter.All;
    public string? Endpoint { get; init; }
    public string? SagaType { get; init; }
    public string? TimeoutType { get; init; }
    public TimeoutSortField Sort { get; init; } = TimeoutSortField.Due;
    public bool Descending { get; init; }
    public int Page { get; init; } = 1;
    public int PerPage { get; init; } = 50;
    public required DateTime NowUtc { get; init; }
    public required TimeSpan OverdueGracePeriod { get; init; }

    /// <summary>Timeouts a failed message in the error store carries the ID of. They are failed, whatever their due date.</summary>
    public IReadOnlyCollection<string> FailedTimeoutIds { get; init; } = [];
}

public sealed record TimeoutPage(IReadOnlyList<TimeoutSummary> Items, long TotalCount);

public enum StartOperationOutcome
{
    Started,
    NotFound,
    VersionMismatch,
    NotPending,
    OperationPending
}

public sealed record StartOperationRequest
{
    public required string OperationId { get; init; }
    public required string TimeoutId { get; init; }
    public required long ExpectedVersion { get; init; }
    public required TimeoutOperationKind Kind { get; init; }
    public DateTime? DueUtc { get; init; }
    public required DateTime NowUtc { get; init; }

    /// <summary>A pending operation older than this no longer blocks a new one, so an endpoint that never answers does not lock a timeout.</summary>
    public required TimeSpan PendingOperationTimeout { get; init; }
}

public sealed record StartOperationResult(StartOperationOutcome Outcome, TimeoutDetails? Timeout, long? StoredVersion);

/// <summary>The lowest protocol version of the instances of an endpoint, and whether every instance takes control commands.</summary>
public sealed record EndpointProtocolInfo(string EndpointName, int Major, int Minor, int InstanceCount, bool ControlCommands = true);

public enum ParkReason
{
    UnknownProtocol,
    UnknownMajorVersion,
    UnknownMessageType
}

public sealed record ParkedMessage
{
    public long Seq { get; init; }
    public required DateTime ReceivedUtc { get; init; }
    public required ParkReason Reason { get; init; }
    public required string Protocol { get; init; }
    public string? MessageType { get; init; }
    public string? EndpointName { get; init; }
    public string? HostId { get; init; }
    public DateTime? SentUtc { get; init; }
    public int ProtocolMajor { get; init; }
    public int ProtocolMinor { get; init; }
    public required IReadOnlyDictionary<string, string> Headers { get; init; }
    public required byte[] Body { get; init; }
    public int Size => Body.Length;
}

public sealed record ParkingLimits(long MaxBytes, TimeSpan MaxAge);

public sealed record ParkedEndpointSummary(string? EndpointName, string Protocol, long Count);

public sealed record ParkedSummary(long Count, long Bytes, long DroppedTotal, DateTime? OldestUtc, IReadOnlyList<ParkedEndpointSummary> Endpoints)
{
    public static ParkedSummary Empty { get; } = new(0, 0, 0, null, []);
}

/// <summary>
/// A finished timeout or a saga tombstone is deleted only when it is older than its retention and older than the oldest parked message, so a
/// parked request that was sent before the finished state was recorded does not meet a store that has forgotten it. The age of a parked message
/// is the earlier of its receive time and the send time the sender wrote, and it is never taken as older than <c>NowUtc - Parking.MaxAge</c>.
/// That floor makes the hold end at the creation or terminal time plus <see cref="ParkingLimits.MaxAge"/>, however old the send times are or
/// how many messages keep arriving. The floor does not shorten a retention that is longer than that.
/// </summary>
public sealed record RetentionPolicy
{
    public required DateTime NowUtc { get; init; }
    public required TimeSpan HistoryRetention { get; init; }
    public required TimeSpan TerminalRetention { get; init; }
    public required TimeSpan TombstoneRetention { get; init; }
    public required TimeSpan OperationRetention { get; init; }
    public required TimeSpan InstanceRetention { get; init; }
    public required ParkingLimits Parking { get; init; }
    public int BatchSize { get; init; } = 5000;

    /// <summary>
    /// Returns the time before which a finished timeout or a tombstone may be deleted: the cutoff of its <paramref name="retention"/>, or an
    /// earlier one while a parked message holds it. <paramref name="oldestParkedUtc"/> is the earlier of receive and send time of the parked
    /// message that is oldest by that measure, or null when nothing is parked.
    /// </summary>
    public DateTime CutoffWithParkedHold(TimeSpan retention, DateTime? oldestParkedUtc)
    {
        var cutoff = NowUtc - retention;
        if (oldestParkedUtc is not { } oldest)
        {
            return cutoff;
        }

        var floor = NowUtc - Parking.MaxAge;
        var held = oldest > floor ? oldest : floor;
        return held < cutoff ? held : cutoff;
    }
}

public sealed record RetentionResult(
    int HistoryDeleted,
    int TerminalTimeoutsDeleted,
    int TombstonesDeleted,
    int OperationsDeleted,
    int InstancesDeleted,
    int ParkedDropped,
    bool MoreWork)
{
    public static RetentionResult None { get; } = new(0, 0, 0, 0, 0, 0, false);
}

/// <summary>The longest values a store keeps. The component rejects an event beyond them, because a value a store cannot keep would fail its batch for ever.</summary>
public static class TimeoutFieldLimits
{
    public const int Id = 64;
    public const int Name = 400;
    public const int Queue = 400;
    public const int Routing = 2000;
    public const int CorrelationValue = 1024;
    public const int ContentType = 128;
    public const int Reason = 256;
    public const int Protocol = 64;
}
