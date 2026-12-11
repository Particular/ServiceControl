namespace ServiceControl.TimeoutManagement.Ingestion;

using NServiceBus.Transport;

/// <summary>What the ingestion watchdog last reported, for the health check, and the dispatcher of the receiving infrastructure while it runs.</summary>
public sealed class TimeoutIngestionState
{
    public string? LastFailure { get; private set; }

    public void ReportError(string message) => LastFailure = message;

    public void Clear() => LastFailure = null;

    /// <summary>The dispatcher that sends commands to endpoints, or null while the receiver is down.</summary>
    public IMessageDispatcher? Dispatcher { get; set; }
}
