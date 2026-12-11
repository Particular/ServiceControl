namespace ServiceControl.TimeoutManagement.Persistence.EFCore;

/// <summary>Current state of one timeout. Terminal rows stay until terminal retention, because they are what makes a late event of a lower version harmless.</summary>
public class TimeoutEntity
{
    public required string TimeoutId { get; set; }
    public long Version { get; set; }
    public byte Rank { get; set; }
    public byte State { get; set; }
    public required string EndpointName { get; set; }
    public string? SagaType { get; set; }
    public string? SagaId { get; set; }
    public string? TimeoutType { get; set; }
    public DateTime? DueUtc { get; set; }
    public DateTime? RequestedUtc { get; set; }
    public DateTime LastChangedUtc { get; set; }
    public DateTime? TerminalUtc { get; set; }
    public string? ControlQueue { get; set; }
    public bool ControlCommands { get; set; } = true;
    public string? Routing { get; set; }
    public string? MessageId { get; set; }
    public string? CorrelationValue { get; set; }
    public string? PayloadContentType { get; set; }
    public byte[]? Payload { get; set; }

    /// <summary>The version the stored details (due time, payload, type) come from.</summary>
    public long? DetailsVersion { get; set; }
}

public class TimeoutHistoryEntity
{
    public required string TimeoutId { get; set; }
    public long Version { get; set; }
    public byte EventType { get; set; }

    /// <summary>The operation ID, or an empty string. Two operator requests for one version are two entries.</summary>
    public required string OperationKey { get; set; }

    public DateTime ReceivedUtc { get; set; }
    public DateTime SentUtc { get; set; }
    public DateTime? DueUtc { get; set; }
    public string? OperationId { get; set; }
    public string? Reason { get; set; }
    public string? RequestedChange { get; set; }
}

public class TimeoutOperationEntity
{
    public required string OperationId { get; set; }
    public required string TimeoutId { get; set; }
    public byte Kind { get; set; }
    public long ExpectedVersion { get; set; }
    public byte Status { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
}

public class SagaTombstoneEntity
{
    public required string EndpointName { get; set; }
    public required string SagaId { get; set; }
    public DateTime CreatedUtc { get; set; }
}

public class ParkedMessageEntity
{
    public long Seq { get; set; }
    public DateTime ReceivedUtc { get; set; }
    public byte Reason { get; set; }
    public required string Protocol { get; set; }
    public string? MessageType { get; set; }
    public string? EndpointName { get; set; }
    public string? HostId { get; set; }
    public DateTime? SentUtc { get; set; }
    public int ProtocolMajor { get; set; }
    public int ProtocolMinor { get; set; }
    public required string Headers { get; set; }
    public required byte[] Body { get; set; }
    public int Size { get; set; }
}

public class EndpointInstanceEntity
{
    public required string EndpointName { get; set; }
    public required string HostId { get; set; }
    public int ProtocolMajor { get; set; }
    public int ProtocolMinor { get; set; }
    public bool ControlCommands { get; set; } = true;
    public DateTime LastSentUtc { get; set; }
    public DateTime LastReceivedUtc { get; set; }
}

public class LeaseEntity
{
    public required string Name { get; set; }
    public required string Owner { get; set; }
    public DateTime ExpiresUtc { get; set; }
}

public class ComponentStateEntity
{
    public required string Key { get; set; }
    public long Value { get; set; }
}
