namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using Particular.Approvals;
using ServiceControl.TimeoutManagement.Commands;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Protocol;
using static ServiceControl.TimeoutManagement.Protocol.SagaTimeoutsProtocol;

/// <summary>
/// The wire samples of protocol saga-timeouts/1.0: the transport headers and the JSON body of every message in both directions.
/// The approved files in <c>ApprovalFiles/WireContractApprovals.*.approved.txt</c> are what Core deserializes and handles in its own tests,
/// so a change to one of them is a protocol change.
/// </summary>
[TestFixture]
class WireContractApprovals
{
    static readonly DateTimeOffset Sent = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    static readonly WirePayload Payload = new() { ContentType = "application/json", Bytes = Encoding.UTF8.GetBytes("{\"orderId\":\"order-1\"}") };
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    static string Sample(IReadOnlyDictionary<string, string> headers, byte[] body)
    {
        var builder = new StringBuilder();
        foreach (var header in headers.OrderBy(h => h.Key, StringComparer.Ordinal))
        {
            builder.AppendLine($"{header.Key}: {header.Value}");
        }

        builder.AppendLine();
        using var document = JsonDocument.Parse(body);
        builder.AppendLine(JsonSerializer.Serialize(document.RootElement, Indented));
        return builder.ToString();
    }

    static (string Name, string Sample, object Dto)[] Events() =>
    [
        (WireNames.TimeoutRequested, Event(WireNames.TimeoutRequested, JsonSerializer.SerializeToUtf8Bytes(new WireTimeoutRequested
        {
            TimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", Version = 1, EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11",
            SagaType = "Sales.OrderSaga", SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90", SentUtc = Sent, ControlQueue = "Sales.control", Routing = "tenant-a",
            TimeoutType = "Sales.OrderTimedOut", DueUtc = Sent.AddHours(1), TimeoutMessageId = "0a1b2c3d4e5f60718293a4b5c6d7e8fa", CorrelationValue = "order-1", Payload = Payload
        }, SagaTimeoutsJsonContext.Default.WireTimeoutRequested)), null),
        (WireNames.TimeoutRequested + ".noControlCommands", Event(WireNames.TimeoutRequested, JsonSerializer.SerializeToUtf8Bytes(new WireTimeoutRequested
        {
            TimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", Version = 1, EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11",
            SagaType = "Sales.OrderSaga", SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90", SentUtc = Sent, ControlQueue = string.Empty, ControlCommands = false,
            TimeoutType = "Sales.OrderTimedOut", DueUtc = Sent.AddHours(1), TimeoutMessageId = "0a1b2c3d4e5f60718293a4b5c6d7e8fa", CorrelationValue = "order-1", Payload = Payload
        }, SagaTimeoutsJsonContext.Default.WireTimeoutRequested)), null),
        (WireNames.TimeoutRescheduled, Event(WireNames.TimeoutRescheduled, JsonSerializer.SerializeToUtf8Bytes(new WireTimeoutRescheduled
        {
            TimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", Version = 2, EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11",
            SagaType = "Sales.OrderSaga", SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90", SentUtc = Sent.AddMinutes(5), ControlQueue = "Sales.control", OperationId = "op-1",
            TimeoutType = "Sales.OrderTimedOut", DueUtc = Sent.AddDays(1), TimeoutMessageId = "0a1b2c3d4e5f60718293a4b5c6d7e8fb", Payload = Payload
        }, SagaTimeoutsJsonContext.Default.WireTimeoutRescheduled)), null),
        (WireNames.TimeoutCanceled, Event(WireNames.TimeoutCanceled, JsonSerializer.SerializeToUtf8Bytes(new WireTimeoutCanceled
        {
            TimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", Version = 2, EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11",
            SagaType = "Sales.OrderSaga", SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90", SentUtc = Sent.AddMinutes(10), ControlQueue = "Sales.control", OperationId = "op-2"
        }, SagaTimeoutsJsonContext.Default.WireTimeoutCanceled)), null),
        (WireNames.TimeoutTriggered, Event(WireNames.TimeoutTriggered, JsonSerializer.SerializeToUtf8Bytes(new WireTimeoutTriggered
        {
            TimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", Version = 2, EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11",
            SagaType = "Sales.OrderSaga", SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90", SentUtc = Sent.AddHours(1), ControlQueue = "Sales.control"
        }, SagaTimeoutsJsonContext.Default.WireTimeoutTriggered)), null),
        (WireNames.TimeoutChangeRejected, Event(WireNames.TimeoutChangeRejected, JsonSerializer.SerializeToUtf8Bytes(new WireTimeoutChangeRejected
        {
            TimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9", Version = 2, EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11",
            SagaType = "Sales.OrderSaga", SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90", SentUtc = Sent.AddMinutes(7), ControlQueue = "Sales.control", OperationId = "op-3",
            Reason = "versionMismatch", RequestedChange = "cancel"
        }, SagaTimeoutsJsonContext.Default.WireTimeoutChangeRejected)), null),
        (WireNames.SagaCompleted, Event(WireNames.SagaCompleted, JsonSerializer.SerializeToUtf8Bytes(new WireSagaCompleted
        {
            EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11", SagaType = "Sales.OrderSaga", SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90", SentUtc = Sent.AddHours(2)
        }, SagaTimeoutsJsonContext.Default.WireSagaCompleted)), null),
        (WireNames.EndpointStarted, Event(WireNames.EndpointStarted, JsonSerializer.SerializeToUtf8Bytes(new WireEndpointStarted
        {
            EndpointName = "Sales", HostId = "6f1d3f0e-2c5b-4f55-9d41-0b7d0f7a9e11", SentUtc = Sent, Protocol = "saga-timeouts/1.0"
        }, SagaTimeoutsJsonContext.Default.WireEndpointStarted)), null)
    ];

    static string Event(string name, byte[] body) => Sample(
        new Dictionary<string, string> { [Headers.Protocol] = "saga-timeouts/1.0", [Headers.EnclosedMessageTypes] = name },
        body);

    [TestCase(WireNames.TimeoutRequested, "TimeoutRequested")]
    [TestCase(WireNames.TimeoutRequested + ".noControlCommands", "TimeoutRequested.noControlCommands")]
    [TestCase(WireNames.TimeoutRescheduled, "TimeoutRescheduled")]
    [TestCase(WireNames.TimeoutCanceled, "TimeoutCanceled")]
    [TestCase(WireNames.TimeoutTriggered, "TimeoutTriggered")]
    [TestCase(WireNames.TimeoutChangeRejected, "TimeoutChangeRejected")]
    [TestCase(WireNames.SagaCompleted, "SagaCompleted")]
    [TestCase(WireNames.EndpointStarted, "EndpointStarted")]
    public void Event_samples_are_approved(string wireName, string scenario) =>
        Approver.Verify(Events().Single(e => e.Name == wireName).Sample, scenario: $"event.{scenario}");

    [Test]
    public void Every_event_sample_is_understood_by_ingestion()
    {
        foreach (var (name, _, _) in Events())
        {
            var sample = Events().Single(e => e.Name == name).Sample;
            var split = sample.Split("\r\n\r\n", 2, StringSplitOptions.None);
            if (split.Length < 2)
            {
                split = sample.Split("\n\n", 2, StringSplitOptions.None);
            }

            var headers = split[0].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split(": ", 2)).ToDictionary(p => p[0], p => p[1]);

            Assert.That(TimeoutMessageParser.Parse(headers, Encoding.UTF8.GetBytes(split[1]), DateTime.UtcNow), Is.TypeOf<ParseResult.Understood>(), name);
        }
    }

    static TimeoutDetails Timeout(string routing) => new()
    {
        Summary = new TimeoutSummary
        {
            TimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9",
            Version = 2,
            State = TimeoutState.Pending,
            EndpointName = "Sales",
            SagaType = "Sales.OrderSaga",
            SagaId = "2f9c1a52-5d38-4a5b-8d0e-3b6d5a1c7e90",
            LastChangedUtc = Sent.UtcDateTime,
            ControlQueue = "Sales.control"
        },
        Routing = routing
    };

    static string Command(TimeoutOperationKind kind, string routing, DateTime? due, TimeoutPayload payload)
    {
        var message = TimeoutCommandService.BuildCommand(Timeout(routing), "op-42", kind, expectedVersion: 2, due, payload);
        // The message id is random; it must be a guid and the same in the header and on the transport message.
        Assert.That(message.Headers[Headers.MessageId], Is.EqualTo(message.MessageId));
        Assert.That(Guid.TryParse(message.MessageId, out _), Is.True);
        var headers = new Dictionary<string, string>(message.Headers) { [Headers.MessageId] = "<new guid>" };
        return Sample(headers, message.Body.ToArray());
    }

    [Test]
    public void Reschedule_command_is_approved() =>
        Approver.Verify(Command(TimeoutOperationKind.Reschedule, "tenant-a", Sent.UtcDateTime.AddDays(2), new TimeoutPayload("application/json", Encoding.UTF8.GetBytes("{\"orderId\":\"order-1\",\"edited\":true}"))), scenario: "command.RescheduleTimeout");

    [Test]
    public void Reschedule_command_without_payload_or_routing_is_approved() =>
        Approver.Verify(Command(TimeoutOperationKind.Trigger, null, Sent.UtcDateTime, null), scenario: "command.RescheduleTimeout.minimal");

    [Test]
    public void Cancel_command_is_approved() =>
        Approver.Verify(Command(TimeoutOperationKind.Cancel, "tenant-a", null, null), scenario: "command.CancelTimeout");
}
