namespace ServiceControl.TimeoutManagement.Protocol;

using System;
using System.Text.Json.Serialization;

/// <summary>
/// The bodies of the messages of protocol <c>saga-timeouts/1.x</c>. They are the wire shape and not types shared
/// with the endpoint. Readers ignore fields they do not know, so a later minor version can add optional fields.
/// </summary>
public sealed record WirePayload
{
    public required string ContentType { get; init; }

    /// <summary>The bytes the endpoint's serializer produced. They are stored and returned unchanged.</summary>
    public required byte[] Bytes { get; init; }
}

public abstract record WireTimeoutEvent
{
    public required string TimeoutId { get; init; }
    public required long Version { get; init; }
    public required string EndpointName { get; init; }
    public required string HostId { get; init; }
    public required string SagaType { get; init; }
    public required string SagaId { get; init; }
    public required DateTimeOffset SentUtc { get; init; }
    /// <summary>Empty when <see cref="ControlCommands"/> is false.</summary>
    public string? ControlQueue { get; init; }

    /// <summary>Written only when false: the endpoint cannot take control commands.</summary>
    public bool? ControlCommands { get; init; }
    public string? Routing { get; init; }
    public string? OperationId { get; init; }
}

public sealed record WireTimeoutRequested : WireTimeoutEvent
{
    public required string TimeoutType { get; init; }
    public required DateTimeOffset DueUtc { get; init; }
    public required string TimeoutMessageId { get; init; }
    public string? CorrelationValue { get; init; }
    public required WirePayload Payload { get; init; }
}

public sealed record WireTimeoutRescheduled : WireTimeoutEvent
{
    public required string TimeoutType { get; init; }
    public required DateTimeOffset DueUtc { get; init; }
    public required string TimeoutMessageId { get; init; }
    public required WirePayload Payload { get; init; }
}

public sealed record WireTimeoutCanceled : WireTimeoutEvent;

public sealed record WireTimeoutTriggered : WireTimeoutEvent;

public sealed record WireTimeoutChangeRejected : WireTimeoutEvent
{
    public required string Reason { get; init; }
    public required string RequestedChange { get; init; }
}

/// <summary>Has no timeout ID or version, because it ends every timeout of the saga.</summary>
public sealed record WireSagaCompleted
{
    public required string EndpointName { get; init; }
    public required string HostId { get; init; }
    public required string SagaType { get; init; }
    public required string SagaId { get; init; }
    public required DateTimeOffset SentUtc { get; init; }
}

public sealed record WireEndpointStarted
{
    public required string EndpointName { get; init; }
    public required string HostId { get; init; }
    public required DateTimeOffset SentUtc { get; init; }
    public required string Protocol { get; init; }
    public bool? ControlCommands { get; init; }
}

public sealed record WireRescheduleTimeout
{
    public required string OperationId { get; init; }
    public required string SagaType { get; init; }
    public required string SagaId { get; init; }
    public required string TimeoutId { get; init; }
    public required long ExpectedVersion { get; init; }
    public required DateTimeOffset DueUtc { get; init; }
    public WirePayload? Payload { get; init; }
}

public sealed record WireCancelTimeout
{
    public required string OperationId { get; init; }
    public required string SagaType { get; init; }
    public required string SagaId { get; init; }
    public required string TimeoutId { get; init; }
    public required long ExpectedVersion { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = false)]
[JsonSerializable(typeof(WireTimeoutRequested))]
[JsonSerializable(typeof(WireTimeoutRescheduled))]
[JsonSerializable(typeof(WireTimeoutCanceled))]
[JsonSerializable(typeof(WireTimeoutTriggered))]
[JsonSerializable(typeof(WireTimeoutChangeRejected))]
[JsonSerializable(typeof(WireSagaCompleted))]
[JsonSerializable(typeof(WireEndpointStarted))]
[JsonSerializable(typeof(WireRescheduleTimeout))]
[JsonSerializable(typeof(WireCancelTimeout))]
public partial class SagaTimeoutsJsonContext : JsonSerializerContext;
