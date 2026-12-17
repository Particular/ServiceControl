namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Protocol;
using static ServiceControl.TimeoutManagement.Protocol.SagaTimeoutsProtocol;

[TestFixture]
class TimeoutMessageParserTests
{
    static ParseResult Parse(IReadOnlyDictionary<string, string> headers, string body) =>
        TimeoutMessageParser.Parse(headers, Encoding.UTF8.GetBytes(body), TestData.Now);

    [Test]
    public void A_requested_event_is_mapped()
    {
        var result = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), TestData.RequestedBody());

        var understood = result as ParseResult.Understood;
        Assert.That(understood, Is.Not.Null, result.ToString());
        var e = understood.Event;
        Assert.Multiple(() =>
        {
            Assert.That(e.EventType, Is.EqualTo(TimeoutEventType.Requested));
            Assert.That(e.TimeoutId, Is.EqualTo("t1"));
            Assert.That(e.Version, Is.EqualTo(1));
            Assert.That(e.EndpointName, Is.EqualTo("Sales"));
            Assert.That(e.ControlQueue, Is.EqualTo("Sales.control"));
            Assert.That(e.DueUtc, Is.EqualTo(new DateTime(2026, 12, 1, 13, 0, 0, DateTimeKind.Utc)));
            Assert.That(e.DueUtc.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(e.Payload.Bytes, Is.EqualTo(Encoding.UTF8.GetBytes("{\"v\":1}")));
            Assert.That(e.Payload.ContentType, Is.EqualTo("application/json"));
            Assert.That(e.CorrelationValue, Is.EqualTo("order-1"));
            Assert.That(e.ProtocolMajor, Is.EqualTo(1));
            Assert.That(e.ReceivedUtc, Is.EqualTo(TestData.Now));
        });
    }

    [Test]
    public void A_later_minor_version_of_a_known_type_is_processed_and_ignores_new_fields()
    {
        var result = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested, "saga-timeouts/1.7"), TestData.RequestedBody(extra: ",\"somethingNew\":{\"a\":1}"));

        var understood = result as ParseResult.Understood;
        Assert.That(understood, Is.Not.Null);
        Assert.That(understood.Event.ProtocolMinor, Is.EqualTo(7));
    }

    [Test]
    public void A_message_without_the_protocol_header_is_invalid()
    {
        var headers = new Dictionary<string, string> { [SagaTimeoutsProtocol.Headers.EnclosedMessageTypes] = SagaTimeoutsProtocol.WireNames.TimeoutRequested };

        Assert.That(Parse(headers, TestData.RequestedBody()), Is.TypeOf<ParseResult.Invalid>());
    }

    [TestCase("saga-timeouts/2.0", ParkReason.UnknownMajorVersion)]
    [TestCase("saga-timeouts/0.9", ParkReason.UnknownMajorVersion)]
    [TestCase("other-protocol/1.0", ParkReason.UnknownProtocol)]
    [TestCase("garbage", ParkReason.UnknownProtocol)]
    public void An_unknown_protocol_or_major_version_is_parked(string protocol, ParkReason reason)
    {
        var result = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested, protocol), TestData.RequestedBody());

        var park = result as ParseResult.Park;
        Assert.That(park, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(park.Message.Reason, Is.EqualTo(reason));
            Assert.That(park.Message.Protocol, Is.EqualTo(protocol));
            Assert.That(park.Message.EndpointName, Is.EqualTo("Sales"));
            Assert.That(park.Message.HostId, Is.EqualTo("host-1"));
            Assert.That(park.Message.SentUtc, Is.EqualTo(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)));
            Assert.That(park.Message.Body, Is.EqualTo(Encoding.UTF8.GetBytes(TestData.RequestedBody())));
        });
    }

    [Test]
    public void An_unknown_message_type_of_a_known_major_is_parked()
    {
        var result = Parse(TestData.Headers("NServiceBus.SagaTimeouts.SomethingNew", "saga-timeouts/1.3"), "{\"endpointName\":\"Sales\"}");

        var park = result as ParseResult.Park;
        Assert.That(park, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(park.Message.Reason, Is.EqualTo(ParkReason.UnknownMessageType));
            Assert.That(park.Message.ProtocolMinor, Is.EqualTo(3));
            Assert.That(park.Message.MessageType, Is.EqualTo("NServiceBus.SagaTimeouts.SomethingNew"));
        });
    }

    [Test]
    public void A_parked_message_with_an_unreadable_body_is_still_parked()
    {
        var result = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested, "saga-timeouts/9.0"), "not json");

        var park = result as ParseResult.Park;
        Assert.That(park, Is.Not.Null);
        Assert.That(park.Message.EndpointName, Is.Null);
    }

    [TestCase("not json")]
    [TestCase("{}")]
    [TestCase("[]")]
    public void An_unreadable_body_of_a_known_type_is_invalid(string body) =>
        Assert.That(Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), body), Is.TypeOf<ParseResult.Invalid>());

    [Test]
    public void A_value_longer_than_the_store_keeps_is_invalid()
    {
        var body = TestData.RequestedBody().Replace("Sales.OrderSaga", new string('x', TimeoutFieldLimits.Name + 1));

        Assert.That(Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), body), Is.TypeOf<ParseResult.Invalid>());
    }

    [Test]
    public void A_version_below_one_is_invalid() =>
        Assert.That(Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), TestData.RequestedBody(version: 0)), Is.TypeOf<ParseResult.Invalid>());

    [Test]
    public void A_saga_completed_event_has_no_timeout_id()
    {
        var body = "{\"endpointName\":\"Sales\",\"hostId\":\"h\",\"sagaType\":\"S\",\"sagaId\":\"saga-1\",\"sentUtc\":\"2026-12-01T12:00:00Z\"}";

        var understood = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.SagaCompleted), body) as ParseResult.Understood;

        Assert.That(understood, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(understood.Event.EventType, Is.EqualTo(TimeoutEventType.SagaCompleted));
            Assert.That(understood.Event.TimeoutId, Is.Null);
            Assert.That(understood.Event.SagaId, Is.EqualTo("saga-1"));
        });
    }

    [Test]
    public void An_endpoint_started_event_reports_the_protocol_of_the_instance()
    {
        var body = "{\"endpointName\":\"Sales\",\"hostId\":\"h\",\"sentUtc\":\"2026-12-01T12:00:00Z\",\"protocol\":\"saga-timeouts/1.4\"}";

        var understood = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.EndpointStarted, "saga-timeouts/1.4"), body) as ParseResult.Understood;

        Assert.That(understood, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(understood.Event.EventType, Is.EqualTo(TimeoutEventType.EndpointStarted));
            Assert.That(understood.Event.ProtocolMinor, Is.EqualTo(4));
        });
    }

    [Test]
    public void A_change_rejection_carries_the_reason_and_the_operation()
    {
        var body = "{\"timeoutId\":\"t1\",\"version\":2,\"endpointName\":\"Sales\",\"hostId\":\"h\",\"sagaType\":\"S\",\"sagaId\":\"s\",\"sentUtc\":\"2026-12-01T12:00:00Z\",\"controlQueue\":\"Sales.control\",\"operationId\":\"op-1\",\"reason\":\"versionMismatch\",\"requestedChange\":\"cancel\"}";

        var understood = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutChangeRejected), body) as ParseResult.Understood;

        Assert.That(understood, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(understood.Event.Reason, Is.EqualTo("versionMismatch"));
            Assert.That(understood.Event.OperationId, Is.EqualTo("op-1"));
            Assert.That(understood.Event.RequestedChange, Is.EqualTo("cancel"));
        });
    }

    [Test]
    public void The_message_type_header_may_carry_several_types()
    {
        var headers = TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested + ";Other.Type");

        Assert.That(Parse(headers, TestData.RequestedBody()), Is.TypeOf<ParseResult.Understood>());
    }

    [Test]
    public void An_event_without_control_commands_has_an_empty_control_queue_and_is_understood()
    {
        var body = TestData.RequestedBody().Replace("\"controlQueue\":\"Sales.control\"", "\"controlQueue\":\"\",\"controlCommands\":false");

        var understood = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), body) as ParseResult.Understood;

        Assert.That(understood, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(understood.Event.ControlCommands, Is.False);
            Assert.That(understood.Event.ControlQueue, Is.Null);
        });
    }

    [Test]
    public void An_absent_control_commands_field_means_true()
    {
        var understood = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), TestData.RequestedBody()) as ParseResult.Understood;

        Assert.That(understood.Event.ControlCommands, Is.True);
    }

    [Test]
    public void An_endpoint_started_event_can_report_that_the_endpoint_takes_no_control_commands()
    {
        var body = "{\"endpointName\":\"Sales\",\"hostId\":\"h\",\"sentUtc\":\"2026-12-01T12:00:00Z\",\"protocol\":\"saga-timeouts/1.0\",\"controlCommands\":false}";

        var understood = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.EndpointStarted), body) as ParseResult.Understood;

        Assert.That(understood.Event.ControlCommands, Is.False);
    }

    [TestCase("timeoutNotFound")]
    [TestCase("sagaNotFound")]
    [TestCase("unsupported")]
    [TestCase("routingMissing")]
    public void A_rejection_with_version_zero_and_no_saga_details_is_understood(string reason)
    {
        var body = "{\"timeoutId\":\"t1\",\"version\":0,\"endpointName\":\"Sales\",\"hostId\":\"\",\"sagaType\":\"\",\"sagaId\":\"\",\"sentUtc\":\"2026-12-01T12:00:00Z\",\"controlQueue\":\"\",\"operationId\":\"op-1\",\"reason\":\"" + reason + "\",\"requestedChange\":\"cancel\"}";

        var understood = Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutChangeRejected), body) as ParseResult.Understood;

        Assert.That(understood, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(understood.Event.Version, Is.EqualTo(0));
            Assert.That(understood.Event.Reason, Is.EqualTo(reason));
            Assert.That(understood.Event.OperationId, Is.EqualTo("op-1"));
        });
    }

    [TestCase(WireNames.TimeoutRequested)]
    [TestCase(WireNames.TimeoutCanceled)]
    [TestCase(WireNames.TimeoutTriggered)]
    public void Version_zero_is_invalid_for_every_event_but_a_rejection(string wireName)
    {
        var body = TestData.RequestedBody(version: 0);

        Assert.That(Parse(TestData.Headers(wireName), body), Is.TypeOf<ParseResult.Invalid>());
    }

    [Test]
    public void A_negative_rejection_version_is_invalid()
    {
        var body = "{\"timeoutId\":\"t1\",\"version\":-1,\"endpointName\":\"Sales\",\"hostId\":\"h\",\"sagaType\":\"S\",\"sagaId\":\"s\",\"sentUtc\":\"2026-12-01T12:00:00Z\",\"controlQueue\":\"q\",\"reason\":\"timeoutNotFound\",\"requestedChange\":\"cancel\"}";

        Assert.That(Parse(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutChangeRejected), body), Is.TypeOf<ParseResult.Invalid>());
    }
}
