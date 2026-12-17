namespace ServiceControl.TimeoutManagement.Api;

using System;
using System.Text.Json.Serialization;

// The shapes of the shared contracts, sections 4 and 4.1. Names are pinned because the primary serializes snake_case by default.

public sealed record PayloadModel(
    [property: JsonPropertyName("contentType")] string ContentType,
    [property: JsonPropertyName("bytes")] byte[] Bytes);

public sealed record PendingOperationModel(
    [property: JsonPropertyName("operationId")] string OperationId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("requestedUtc")] DateTime RequestedUtc);

public record TimeoutItemModel
{
    [JsonPropertyName("timeoutId")] public required string TimeoutId { get; init; }
    [JsonPropertyName("version")] public long Version { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("endpointName")] public required string EndpointName { get; init; }
    [JsonPropertyName("sagaType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SagaType { get; init; }
    [JsonPropertyName("sagaId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SagaId { get; init; }
    [JsonPropertyName("timeoutType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TimeoutType { get; init; }
    [JsonPropertyName("dueUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTime? DueUtc { get; init; }
    [JsonPropertyName("requestedUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTime? RequestedUtc { get; init; }
    [JsonPropertyName("lastChangedUtc")] public DateTime LastChangedUtc { get; init; }
    [JsonPropertyName("canManage")] public bool CanManage { get; init; }
    [JsonPropertyName("cannotManageReason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CannotManageReason { get; init; }
    [JsonPropertyName("pendingOperation"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PendingOperationModel? PendingOperation { get; init; }
    [JsonPropertyName("failedMessageId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FailedMessageId { get; init; }
}

public sealed record TimeoutDetailsModel : TimeoutItemModel
{
    [JsonPropertyName("payload"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PayloadModel? Payload { get; init; }
    [JsonPropertyName("correlationValue"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CorrelationValue { get; init; }
    [JsonPropertyName("controlQueue"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ControlQueue { get; init; }
    [JsonPropertyName("endpointProtocol"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? EndpointProtocol { get; init; }
}

public sealed record HistoryEntryModel(
    [property: JsonPropertyName("eventType")] string EventType,
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("sentUtc")] DateTime SentUtc,
    [property: JsonPropertyName("dueUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? DueUtc,
    [property: JsonPropertyName("operationId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OperationId,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);

public sealed record GroupModel(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("count")] int Count);

public sealed record OperationModel(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);

public sealed record AcceptedModel([property: JsonPropertyName("operationId")] string OperationId);

public sealed record ConflictModel(
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("storedVersion")] long? StoredVersion,
    [property: JsonPropertyName("message")] string Message);

public sealed record RescheduleBody
{
    [JsonPropertyName("expectedVersion")] public long? ExpectedVersion { get; init; }
    [JsonPropertyName("dueUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? DueUtc { get; init; }
    [JsonPropertyName("payload"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PayloadModel? Payload { get; init; }
}

public sealed record VersionBody
{
    [JsonPropertyName("expectedVersion")] public long? ExpectedVersion { get; init; }
}
