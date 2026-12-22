namespace ServiceControl.AcceptanceTests.Timeouts
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net;
    using System.Net.Http.Json;
    using System.Text;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using System.Threading.Tasks;
    using AcceptanceTesting;
    using AcceptanceTesting.EndpointTemplates;
    using NServiceBus;
    using NServiceBus.AcceptanceTesting;
    using NServiceBus.Routing;
    using NServiceBus.Transport;
    using NUnit.Framework;
    using ServiceBus.Management.Infrastructure.Settings;

    /// <summary>
    /// Sends protocol messages to the timeout queue of the primary and reads them back over the API. It runs on the SQL storage types,
    /// the only ones that have timeout storage.
    /// </summary>
    [TestFixture]
    class When_timeout_events_are_reported : AcceptanceTest
    {
        static readonly string TimeoutQueue = $"{Settings.DEFAULT_INSTANCE_NAME}.timeouts";

        [Test]
        public async Task Should_list_the_timeout_and_expose_its_history_and_protocol()
        {
            var checks = new Checks();

            await Define<Context>()
                .WithEndpoint<Reporter>()
                .Done(async c =>
                {
                    var result = await this.TryGetMany<TimeoutItem>("/api/timeouts", t => t.TimeoutId == Context.FixedTimeoutId);
                    if (!result)
                    {
                        return false;
                    }

                    checks.Item = result.Items.Single();
                    var protocol = await this.GetRaw("/api/timeouts/protocol");
                    checks.ProtocolStatus = protocol.StatusCode;
                    checks.Protocol = await protocol.Content.ReadAsStringAsync();
                    checks.History = await (await this.GetRaw($"/api/timeouts/{Context.FixedTimeoutId}/history")).Content.ReadAsStringAsync();
                    checks.Details = await (await this.GetRaw($"/api/timeouts/{Context.FixedTimeoutId}")).Content.ReadFromJsonAsync<TimeoutDetails>();
                    return true;
                })
                .Run();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(checks.Item.Status, Is.EqualTo("pending"));
                Assert.That(checks.Item.EndpointName, Is.EqualTo("Sales"));
                Assert.That(checks.Item.CanManage, Is.True, checks.Item.CannotManageReason);
                Assert.That(checks.ProtocolStatus, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(checks.Protocol, Does.Contain("saga-timeouts").And.Contain("1.0"));
                Assert.That(checks.History, Does.Contain("\"requested\""));
                Assert.That(Encoding.UTF8.GetString(checks.Details.Payload.Bytes), Is.EqualTo("{\"orderId\":1}"));
            }
        }

        [Test]
        public async Task Should_send_a_cancel_command_to_the_control_queue_and_refuse_a_stale_version()
        {
            var checks = new Checks();

            await Define<Context>()
                .WithEndpoint<Reporter>()
                .Done(async c =>
                {
                    if (!await this.TryGetMany<TimeoutItem>("/api/timeouts", t => t.TimeoutId == Context.FixedTimeoutId))
                    {
                        return false;
                    }

                    var url = $"/api/timeouts/{Context.FixedTimeoutId}/cancel";
                    var accepted = await HttpClient.PostAsJsonAsync(url, new { expectedVersion = 1 });
                    checks.AcceptedStatus = accepted.StatusCode;
                    checks.AcceptedBody = await accepted.Content.ReadAsStringAsync();
                    checks.StaleStatus = (await HttpClient.PostAsJsonAsync(url, new { expectedVersion = 9 })).StatusCode;
                    return true;
                })
                .Run();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(checks.AcceptedStatus, Is.EqualTo(HttpStatusCode.Accepted), checks.AcceptedBody);
                Assert.That(checks.AcceptedBody, Does.Contain("operationId"));
                Assert.That(checks.StaleStatus, Is.EqualTo(HttpStatusCode.Conflict));
            }
        }

        [Test]
        public async Task Should_advertise_the_timeout_queue_in_the_connection_details()
        {
            string connection = null;

            await Define<Context>()
                .Done(async c =>
                {
                    connection = await (await this.GetRaw("/api/connection")).Content.ReadAsStringAsync();
                    return true;
                })
                .Run();

            Assert.That(connection, Does.Contain($"\"TimeoutManagementQueue\":\"{TimeoutQueue}\""));
        }

        class Checks
        {
            public TimeoutItem Item { get; set; }
            public HttpStatusCode ProtocolStatus { get; set; }
            public string Protocol { get; set; }
            public string History { get; set; }
            public TimeoutDetails Details { get; set; }
            public HttpStatusCode AcceptedStatus { get; set; }
            public string AcceptedBody { get; set; }
            public HttpStatusCode StaleStatus { get; set; }
        }

        public class Reporter : EndpointConfigurationBuilder
        {
            public Reporter() => EndpointSetup<DefaultServerWithoutAudit>(c => c.EnableFeature<SendEvent>());

            class SendEvent : DispatchRawMessages<Context>
            {
                protected override TransportOperations CreateMessage(Context context)
                {
                    var body = "{\"timeoutId\":\"" + Context.FixedTimeoutId + "\",\"version\":1,\"endpointName\":\"Sales\",\"hostId\":\"" + Guid.NewGuid() + "\"," +
                               "\"sagaType\":\"Sales.OrderSaga\",\"sagaId\":\"saga-1\",\"sentUtc\":\"" + DateTime.UtcNow.ToString("O") + "\",\"controlQueue\":\"timeouts-control-sink\"," +
                               "\"timeoutType\":\"Sales.OrderTimedOut\",\"dueUtc\":\"" + DateTime.UtcNow.AddHours(1).ToString("O") + "\",\"timeoutMessageId\":\"m1\",\"correlationValue\":\"1\"," +
                               "\"payload\":{\"contentType\":\"application/json\",\"bytes\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"orderId\":1}")) + "\"}}";

                    var headers = new Dictionary<string, string>
                    {
                        ["NServiceBus.SagaTimeouts.Protocol"] = "saga-timeouts/1.0",
                        [Headers.EnclosedMessageTypes] = "NServiceBus.SagaTimeouts.TimeoutRequested",
                        [Headers.MessageId] = Guid.NewGuid().ToString()
                    };

                    context.TimeoutId = Context.FixedTimeoutId;
                    return new TransportOperations(new TransportOperation(
                        new OutgoingMessage(headers[Headers.MessageId], headers, Encoding.UTF8.GetBytes(body)),
                        new UnicastAddressTag(TimeoutQueue)));
                }
            }
        }

        public class Context : ScenarioContext
        {
            public const string FixedTimeoutId = "0a1b2c3d4e5f60718293a4b5c6d7e8f9";
            public string TimeoutId { get; set; }
        }

        class TimeoutItem
        {
            [JsonPropertyName("timeoutId")] public string TimeoutId { get; set; }
            [JsonPropertyName("status")] public string Status { get; set; }
            [JsonPropertyName("endpointName")] public string EndpointName { get; set; }
            [JsonPropertyName("canManage")] public bool CanManage { get; set; }
            [JsonPropertyName("cannotManageReason")] public string CannotManageReason { get; set; }
        }

        class TimeoutDetails : TimeoutItem
        {
            [JsonPropertyName("payload")] public PayloadDto Payload { get; set; }
        }

        class PayloadDto
        {
            [JsonPropertyName("bytes")] public byte[] Bytes { get; set; }
        }
    }
}
