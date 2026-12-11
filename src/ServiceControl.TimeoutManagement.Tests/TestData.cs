namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using NServiceBus.Extensibility;
using NServiceBus.Transport;
using ServiceControl.Infrastructure.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Protocol;

static class TestData
{
    public static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    public static TimeoutEvent Event(
        TimeoutEventType type,
        string timeoutId = "t1",
        long version = 1,
        string endpoint = "Sales",
        string sagaId = "saga-1",
        DateTime? sent = null,
        DateTime? due = null,
        string operationId = null,
        string reason = null,
        string host = "host-1",
        int major = 1,
        int minor = 0,
        string timeoutType = "Sales.OrderTimedOut",
        byte[] payload = null,
        DateTime? received = null,
        bool controlCommands = true) => new()
        {
            EventType = type,
            TimeoutId = type is TimeoutEventType.SagaCompleted or TimeoutEventType.EndpointStarted ? null : timeoutId,
            Version = version,
            EndpointName = endpoint,
            HostId = host,
            SagaType = "Sales.OrderSaga",
            SagaId = sagaId,
            SentUtc = sent ?? Now,
            ControlQueue = controlCommands ? $"{endpoint}.control" : null,
            ControlCommands = controlCommands,
            OperationId = operationId,
            TimeoutType = TimeoutEventRules.CarriesDetails(type) ? timeoutType : null,
            DueUtc = TimeoutEventRules.CarriesDetails(type) ? due ?? Now.AddHours(1) : null,
            TimeoutMessageId = TimeoutEventRules.CarriesDetails(type) ? $"m{version}" : null,
            CorrelationValue = type == TimeoutEventType.Requested ? "order-1" : null,
            Payload = TimeoutEventRules.CarriesDetails(type) ? new TimeoutPayload("application/json", payload ?? Encoding.UTF8.GetBytes("{\"v\":" + version + "}")) : null,
            Reason = reason,
            RequestedChange = type == TimeoutEventType.ChangeRejected ? "reschedule" : null,
            ProtocolMajor = major,
            ProtocolMinor = minor,
            ReceivedUtc = received ?? sent ?? Now
        };

    public static IReadOnlyDictionary<string, string> Headers(string messageType, string protocol = "saga-timeouts/1.0") => new Dictionary<string, string>
    {
        [SagaTimeoutsProtocol.Headers.Protocol] = protocol,
        [SagaTimeoutsProtocol.Headers.EnclosedMessageTypes] = messageType,
        [SagaTimeoutsProtocol.Headers.MessageId] = Guid.NewGuid().ToString()
    };

    public static byte[] Body(object value) => JsonSerializer.SerializeToUtf8Bytes(value);

    public static string RequestedBody(string timeoutId = "t1", long version = 1, string extra = "") =>
        "{\"timeoutId\":\"" + timeoutId + "\",\"version\":" + version + ",\"endpointName\":\"Sales\",\"hostId\":\"host-1\"," +
        "\"sagaType\":\"Sales.OrderSaga\",\"sagaId\":\"saga-1\",\"sentUtc\":\"2026-12-01T12:00:00Z\",\"controlQueue\":\"Sales.control\"," +
        "\"timeoutType\":\"Sales.OrderTimedOut\",\"dueUtc\":\"2026-12-01T13:00:00Z\",\"timeoutMessageId\":\"m1\",\"correlationValue\":\"order-1\"," +
        "\"payload\":{\"contentType\":\"application/json\",\"bytes\":\"eyJ2IjoxfQ==\"}" + extra + "}";

    public static MessageContext Context(IReadOnlyDictionary<string, string> headers, string body)
    {
        var context = new MessageContext(
            Guid.NewGuid().ToString(),
            new Dictionary<string, string>(headers),
            Encoding.UTF8.GetBytes(body),
            new TransportTransaction(),
            "timeouts",
            new ContextBag());
        context.SetTaskCompletionSource(new System.Threading.Tasks.TaskCompletionSource<bool>());
        return context;
    }
}
