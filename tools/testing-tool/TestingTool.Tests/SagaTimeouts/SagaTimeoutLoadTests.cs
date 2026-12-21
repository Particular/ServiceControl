using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NServiceBus;
using NServiceBus.Extensibility;
using NUnit.Framework;
using TestingTool.Auditing;
using TestingTool.SagaTimeouts;
using TestingTool.Tests.Smoke;

namespace TestingTool.Tests.SagaTimeouts;

public class SagaTimeoutLoadTests
{
    [Test]
    public void A_lifecycle_is_requested_rescheduled_then_canceled_or_triggered_with_stable_identity()
    {
        var factory = new SagaTimeoutLoadMessageFactory("shard", new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T12:00:00Z")));

        var canceled = factory.CreateLifecycle(7, 1);
        var triggered = factory.CreateLifecycle(7, 2);

        AssertLifecycle(canceled, 1, "eyJzZXF1ZW5jZSI6MX0=", "NServiceBus.SagaTimeouts.TimeoutCanceled");
        AssertLifecycle(triggered, 2, "eyJzZXF1ZW5jZSI6Mn0=", "NServiceBus.SagaTimeouts.TimeoutTriggered");

        Assert.That(factory.CreateLifecycle(7, 1).Select(p => p.Headers[Headers.MessageId]), Is.EqualTo(canceled.Select(p => p.Headers[Headers.MessageId])));
        Assert.That(canceled.Concat(triggered).Select(p => p.Headers[Headers.MessageId]).Distinct().ToArray(), Has.Length.EqualTo(6));
        Assert.That(canceled.Select(p => Identifier(p, "timeoutId")).Distinct().ToArray(), Has.Length.EqualTo(1));
        Assert.That(canceled.Select(p => Identifier(p, "sagaId")).Distinct().ToArray(), Has.Length.EqualTo(1));
        Assert.That(Identifier(canceled[0], "timeoutId"), Does.Match("^[0-9a-f]{32}$"));
        Assert.That(Identifier(triggered[0], "timeoutId"), Is.Not.EqualTo(Identifier(canceled[0], "timeoutId")));
        Assert.That(Identifier(canceled[0], "timeoutMessageId"), Is.Not.EqualTo(Identifier(canceled[1], "timeoutMessageId")));
    }

    static string Identifier(RawAuditPayload payload, string name) => JsonNode.Parse(payload.Body.Span)![name]!.GetValue<string>();

    static void AssertLifecycle(IReadOnlyList<RawAuditPayload> lifecycle, int sequence, string payloadBytes, string finalType)
    {
        Assert.That(lifecycle.Select(p => p.Headers[Headers.EnclosedMessageTypes]), Is.EqualTo(new[]
        {
            "NServiceBus.SagaTimeouts.TimeoutRequested",
            "NServiceBus.SagaTimeouts.TimeoutRescheduled",
            finalType
        }));
        Assert.That(lifecycle.Select(p => p.Headers["NServiceBus.SagaTimeouts.Protocol"]), Is.All.EqualTo("saga-timeouts/1.0"));
        Assert.That(lifecycle.Select(p => p.Headers[Headers.ContentType]), Is.All.EqualTo("application/json"));
        Assert.That(lifecycle.Select(p => p.Headers[Headers.TimeSent]), Is.All.EqualTo("2026-12-01 12:00:00:000000 Z"));

        JsonObject Expected(int version, string? dueUtc = null, string? correlationValue = null)
        {
            var body = new JsonObject();
            if (dueUtc is not null)
            {
                body["timeoutType"] = "TestingTool.SagaTimeoutLoad.LoadTimeout";
                body["dueUtc"] = dueUtc;
            }

            if (correlationValue is not null)
            {
                body["correlationValue"] = correlationValue;
            }

            if (dueUtc is not null)
            {
                body["payload"] = new JsonObject { ["contentType"] = "application/json", ["bytes"] = payloadBytes };
            }

            body["version"] = version;
            body["endpointName"] = "TestingTool.SagaTimeoutLoad-shard";
            body["sagaType"] = "TestingTool.SagaTimeoutLoad.LoadSaga";
            body["sentUtc"] = "2026-12-01T12:00:00+00:00";
            body["controlQueue"] = "";
            body["controlCommands"] = false;
            return body;
        }

        JsonObject[] expected =
        [
            Expected(1, "2026-12-01T12:10:00+00:00", $"load-{sequence}"),
            Expected(2, "2026-12-01T12:20:00+00:00"),
            Expected(2)
        ];

        for (var i = 0; i < 3; i++)
        {
            // The ids derive from the shard, run and sequence; the test pins their shape and stability, not their values.
            var actual = JsonNode.Parse(lifecycle[i].Body.Span)!.AsObject();
            Assert.That(Guid.TryParse(actual["hostId"]!.GetValue<string>(), out _), Is.True);
            foreach (var name in new[] { "timeoutId", "sagaId", "hostId", "timeoutMessageId" })
            {
                actual.Remove(name);
            }

            Assert.That(JsonNode.DeepEquals(actual, expected[i]), Is.True, $"event {i}: {actual.ToJsonString()}");
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task The_writer_uses_the_advertised_queue_and_spaces_events_if_supported(bool supportsDelayedDelivery)
    {
        var connectionDetails = """{"settings":{"ErrorQueue":"error"}}""";
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Json(connectionDetails));
        var session = new FakeMessageSession();
        var writer = new DirectTimeoutQueueWriter(
            session,
            new ServiceControlClient(new HttpClient(handler) { BaseAddress = new Uri("http://sc.test") }, NullLogger<ServiceControlClient>.Instance),
            new SagaTimeoutLoadMessageFactory("shard", TimeProvider.System),
            new SelectedTransport("Test", supportsDelayedDelivery),
            TelemetrySetup.CreateMeter(),
            NullLogger<DirectTimeoutQueueWriter>.Instance);

        var refused = await writer.TryStartAsync(1000, null, 1, CancellationToken.None);

        Assert.That(refused, Does.Contain("TimeoutManagementQueue"));
        Assert.That(writer.IsRunning, Is.False);
        Assert.That(session.Sent, Is.Empty);

        connectionDetails = """{"settings":{"ErrorQueue":"error","TimeoutManagementQueue":"Particular.ServiceControl.timeouts"}}""";
        Assert.That(await writer.TryStartAsync(1000, null, 1, CancellationToken.None), Is.Null);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.Sent.Count < 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        writer.Stop();

        Assert.That(session.Sent.Count, Is.GreaterThanOrEqualTo(3));
        Assert.That(session.Sent.Select(s => s.Options.GetDestination()), Is.All.EqualTo("Particular.ServiceControl.timeouts"));
        Assert.That(session.Sent.Take(3).Select(s => s.Options.GetExtensions().Get<RawAuditPayload>().Headers[Headers.EnclosedMessageTypes]), Is.EqualTo(new[]
        {
            "NServiceBus.SagaTimeouts.TimeoutRequested",
            "NServiceBus.SagaTimeouts.TimeoutRescheduled",
            "NServiceBus.SagaTimeouts.TimeoutCanceled"
        }));
        Assert.That(session.Sent.Take(3).Select(s => s.Options.GetDeliveryDelay()), Is.EqualTo(new TimeSpan?[]
        {
            null, supportsDelayedDelivery ? TimeSpan.FromSeconds(10) : null, supportsDelayedDelivery ? TimeSpan.FromSeconds(20) : null
        }));
        Assert.That(writer.IsRunning, Is.False);
        var status = writer.GetStatus();
        Assert.That(status.Running, Is.False);
        Assert.That(status.EventsWritten, Is.GreaterThanOrEqualTo(3));
    }
}
