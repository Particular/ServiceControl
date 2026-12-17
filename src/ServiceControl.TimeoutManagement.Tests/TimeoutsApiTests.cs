namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.Configuration;
using ServiceControl.Infrastructure;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.TimeoutManagement.Api;
using ServiceControl.TimeoutManagement.Commands;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.InMemory;
using ServiceControl.TimeoutManagement.Protocol;
using static ServiceControl.TimeoutManagement.Tests.TestData;

[TestFixture]
class TimeoutsApiTests
{
    InMemoryTimeoutManagementStore store;
    RecordingDispatcher dispatcher;
    TimeoutIngestionState state;
    TimeoutsController controller;
    FakeTimeProvider time;
    Dictionary<string, string> failed;
    RecordingMessageActionAuditLog auditLog;
    static readonly AuditUser Alice = new("alice-sub", "Alice");

    class FakeFailed(Dictionary<string, string> failed) : IFailedTimeoutLookup
    {
        public Task<IReadOnlyDictionary<string, string>> GetFailedTimeouts(System.Threading.CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(failed);
    }

    [SetUp]
    public async Task SetUp()
    {
        store = new InMemoryTimeoutManagementStore();
        dispatcher = new RecordingDispatcher();
        state = new TimeoutIngestionState { Dispatcher = dispatcher };
        time = new FakeTimeProvider(Now);
        failed = [];
        var settings = new TimeoutManagementSettings { Queue = "q" };
        var commands = new TimeoutCommandService(store, state, settings, time, NullLogger<TimeoutCommandService>.Instance);
        auditLog = new RecordingMessageActionAuditLog();
        controller = new TimeoutsController(store, new FakeFailed(failed), commands, settings, time, new OpenIdConnectSettings(new SettingsRootNamespace("ServiceControl"), false, false),
            new StubCurrentUserAccessor(Alice), auditLog)
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { TraceIdentifier = "request-1" } }
        };

        await store.Ingest([Event(TimeoutEventType.Requested, minor: 0)]);
    }

    static T Body<T>(IActionResult result) where T : class => ((ObjectResult)result).Value as T;

    [Test]
    public async Task The_list_returns_items_with_the_contract_names_and_the_total_in_a_header()
    {
        var result = await controller.List(null, null, null, null, null);

        var json = JsonSerializer.Serialize(Body<List<TimeoutItemModel>>(result));
        using var document = JsonDocument.Parse(json);
        var item = document.RootElement[0];
        Assert.Multiple(() =>
        {
            Assert.That(item.GetProperty("timeoutId").GetString(), Is.EqualTo("t1"));
            Assert.That(item.GetProperty("status").GetString(), Is.EqualTo("pending"));
            Assert.That(item.GetProperty("canManage").GetBoolean(), Is.True);
            Assert.That(item.TryGetProperty("cannotManageReason", out _), Is.False);
            Assert.That(item.TryGetProperty("dueUtc", out _), Is.True);
            Assert.That(item.TryGetProperty("lastChangedUtc", out _), Is.True);
            Assert.That(controller.Response.Headers["Total-Count"].ToString(), Is.EqualTo("1"));
        });
    }

    [Test]
    public async Task A_timeout_due_long_ago_is_overdue_and_a_failed_one_links_to_its_failed_message()
    {
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "late", due: Now.AddHours(-1)), Event(TimeoutEventType.Requested, timeoutId: "bad", due: Now.AddHours(-1))]);
        failed["bad"] = "failed-message-7";

        var items = Body<List<TimeoutItemModel>>(await controller.List("all", null, null, null, "dueUtc"));

        Assert.Multiple(() =>
        {
            Assert.That(items.Single(i => i.TimeoutId == "late").Status, Is.EqualTo("overdue"));
            Assert.That(items.Single(i => i.TimeoutId == "bad").Status, Is.EqualTo("failed"));
            Assert.That(items.Single(i => i.TimeoutId == "bad").FailedMessageId, Is.EqualTo("failed-message-7"));
            Assert.That(items.Single(i => i.TimeoutId == "late").FailedMessageId, Is.Null);
        });

        var onlyFailed = Body<List<TimeoutItemModel>>(await controller.List("failed", null, null, null, null));
        Assert.That(onlyFailed.Select(i => i.TimeoutId), Is.EqualTo(new[] { "bad" }));
    }

    [TestCase("nonsense", null)]
    [TestCase(null, "dueUtc,asc")]
    public async Task An_unknown_status_or_sort_is_a_bad_request(string status, string sort) =>
        Assert.That(await controller.List(status, null, null, null, sort), Is.TypeOf<BadRequestObjectResult>());

    [TestCase("-dueUtc")]
    [TestCase("lastChangedUtc")]
    [TestCase("-lastChangedUtc")]
    [TestCase("dueUtc")]
    public void The_contract_sort_values_are_accepted(string sort) =>
        Assert.That(TimeoutsController.TryParseSort(sort, out _, out _), Is.True);

    [Test]
    public async Task A_timeout_that_cannot_be_managed_says_why()
    {
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "done"), Event(TimeoutEventType.Canceled, timeoutId: "done")]);
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "nobody", endpoint: "Unknown", host: null)]);

        var done = Body<TimeoutDetailsModel>(await controller.Get("done"));
        var nobody = Body<TimeoutDetailsModel>(await controller.Get("nobody"));

        Assert.Multiple(() =>
        {
            Assert.That(done.Status, Is.EqualTo("canceled"));
            Assert.That(done.CannotManageReason, Is.EqualTo("The timeout is not pending"));
            Assert.That(nobody.CannotManageReason, Does.StartWith("ServiceControl has not seen which protocol"));
            Assert.That(nobody.CanManage, Is.False);
        });
    }

    [Test]
    public async Task The_details_carry_the_payload_and_the_endpoint_protocol()
    {
        var details = Body<TimeoutDetailsModel>(await controller.Get("t1"));

        Assert.Multiple(() =>
        {
            Assert.That(details.Payload.ContentType, Is.EqualTo("application/json"));
            Assert.That(Encoding.UTF8.GetString(details.Payload.Bytes), Is.EqualTo("{\"v\":1}"));
            Assert.That(details.CorrelationValue, Is.EqualTo("order-1"));
            Assert.That(details.ControlQueue, Is.EqualTo("Sales.control"));
            Assert.That(details.EndpointProtocol, Is.EqualTo("1.0"));
        });
        Assert.That(await controller.Get("nope"), Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public async Task History_uses_the_bare_event_names()
    {
        await store.Ingest([Event(TimeoutEventType.Rescheduled, version: 2), Event(TimeoutEventType.ChangeRejected, version: 2, operationId: "o", reason: "versionMismatch"), Event(TimeoutEventType.SagaCompleted)]);

        var history = Body<List<HistoryEntryModel>>(await controller.History("t1"));

        Assert.That(history.Select(h => h.EventType), Is.EquivalentTo(new[] { "requested", "rescheduled", "changeRejected", "sagaCompleted" }));
        Assert.That(await controller.History("nope"), Is.TypeOf<NotFoundResult>());
    }

    [Test]
    public async Task Groups_are_name_and_count_pairs()
    {
        var groups = Body<List<GroupModel>>(await controller.Groups("endpoint"));

        Assert.That(groups, Is.EqualTo(new[] { new GroupModel("Sales", 1) }));
        Assert.That(await controller.Groups("other"), Is.TypeOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task Cancel_sends_a_control_command_and_answers_202_with_an_operation_that_stays_pending_until_the_outcome()
    {
        var result = await controller.Cancel("t1", new VersionBody { ExpectedVersion = 1 });

        var accepted = Body<AcceptedModel>(result);
        Assert.That(result, Is.TypeOf<AcceptedResult>());
        var sent = dispatcher.Sent.Single();
        using var body = JsonDocument.Parse(sent.Body);
        Assert.Multiple(async () =>
        {
            Assert.That(sent.Destination, Is.EqualTo("Sales.control"));
            Assert.That(sent.Headers[SagaTimeoutsProtocol.Headers.EnclosedMessageTypes], Is.EqualTo(SagaTimeoutsProtocol.WireNames.CancelTimeout));
            Assert.That(sent.Headers[SagaTimeoutsProtocol.Headers.Protocol], Is.EqualTo("saga-timeouts/1.0"));
            Assert.That(sent.Headers[SagaTimeoutsProtocol.Headers.InfrastructureMessage], Is.EqualTo("true"));
            Assert.That(sent.Headers[SagaTimeoutsProtocol.Headers.ContentType], Is.EqualTo(SagaTimeoutsProtocol.ControlContentType));
            Assert.That(body.RootElement.GetProperty("operationId").GetString(), Is.EqualTo(accepted.OperationId));
            Assert.That(body.RootElement.GetProperty("expectedVersion").GetInt64(), Is.EqualTo(1));
            Assert.That(Body<OperationModel>(await controller.Operation(accepted.OperationId)).Status, Is.EqualTo("pending"));
        });

        await store.Ingest([Event(TimeoutEventType.Canceled, operationId: accepted.OperationId)]);
        Assert.That(Body<OperationModel>(await controller.Operation(accepted.OperationId)).Status, Is.EqualTo("succeeded"));
    }

    [Test]
    public async Task Reschedule_and_trigger_send_a_reschedule_command_and_copy_the_routing_header()
    {
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "r") with { Routing = "tenant-a" }]);

        await controller.Reschedule("r", new RescheduleBody
        {
            ExpectedVersion = 1,
            DueUtc = new DateTimeOffset(Now.AddDays(1)),
            Payload = new PayloadModel("application/json", Encoding.UTF8.GetBytes("{}"))
        });
        await controller.Trigger("t1", new VersionBody { ExpectedVersion = 1 });

        using var reschedule = JsonDocument.Parse(dispatcher.Sent[0].Body);
        using var trigger = JsonDocument.Parse(dispatcher.Sent[1].Body);
        Assert.Multiple(() =>
        {
            Assert.That(dispatcher.Sent[0].Headers[SagaTimeoutsProtocol.Headers.Routing], Is.EqualTo("tenant-a"));
            Assert.That(dispatcher.Sent[1].Headers.ContainsKey(SagaTimeoutsProtocol.Headers.Routing), Is.False);
            Assert.That(reschedule.RootElement.GetProperty("dueUtc").GetDateTimeOffset(), Is.EqualTo(new DateTimeOffset(Now.AddDays(1))));
            Assert.That(reschedule.RootElement.GetProperty("payload").GetProperty("contentType").GetString(), Is.EqualTo("application/json"));
            Assert.That(trigger.RootElement.GetProperty("dueUtc").GetDateTimeOffset(), Is.EqualTo(new DateTimeOffset(Now)), "a trigger is a reschedule to now");
            Assert.That(trigger.RootElement.TryGetProperty("payload", out _), Is.False);
        });
    }

    [Test]
    public async Task A_stale_version_is_409_and_nothing_is_sent()
    {
        var result = await controller.Cancel("t1", new VersionBody { ExpectedVersion = 5 });

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<ConflictObjectResult>());
            Assert.That(Body<ConflictModel>(result).StoredVersion, Is.EqualTo(1));
            Assert.That(dispatcher.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task A_second_request_while_one_is_pending_is_409()
    {
        await controller.Cancel("t1", new VersionBody { ExpectedVersion = 1 });

        var second = await controller.Cancel("t1", new VersionBody { ExpectedVersion = 1 });

        Assert.That(Body<ConflictModel>(second).Reason, Is.EqualTo("operationPending"));
    }

    [Test]
    public async Task An_endpoint_whose_protocol_is_unknown_or_too_old_is_422()
    {
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "u", endpoint: "Ghost", host: null)]);
        var unknown = await controller.Cancel("u", new VersionBody { ExpectedVersion = 1 });

        Assert.Multiple(() =>
        {
            Assert.That(unknown, Is.TypeOf<UnprocessableEntityObjectResult>());
            Assert.That(TimeoutCommandService.Unsupported(new ProtocolVersion(1, 0), TimeoutOperationKind.Cancel, true), Is.Null);
            Assert.That(TimeoutCommandService.Unsupported(new ProtocolVersion(0, 9), TimeoutOperationKind.Cancel, false), Is.Not.Null);
            Assert.That(dispatcher.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task A_failed_dispatch_rejects_the_operation_and_answers_503()
    {
        state.Dispatcher = new ThrowingDispatcher();

        var result = await controller.Cancel("t1", new VersionBody { ExpectedVersion = 1 });

        Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(503));
        Assert.That((await store.Get("t1", TimeSpan.Zero, Now)).Summary.PendingOperation, Is.Null);
    }

    [Test]
    public async Task Without_a_receiver_the_commands_answer_503_and_record_nothing()
    {
        state.Dispatcher = null;

        var result = await controller.Cancel("t1", new VersionBody { ExpectedVersion = 1 });

        Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(503));
    }

    [Test]
    public async Task A_missing_body_field_is_a_bad_request_and_an_unknown_timeout_is_404()
    {
        Assert.Multiple(async () =>
        {
            Assert.That(await controller.Cancel("t1", new VersionBody()), Is.TypeOf<BadRequestObjectResult>());
            Assert.That(await controller.Forget("t1", new VersionBody()), Is.TypeOf<BadRequestObjectResult>());
            Assert.That(await controller.Reschedule("t1", new RescheduleBody { ExpectedVersion = 1 }), Is.TypeOf<BadRequestObjectResult>());
            Assert.That(await controller.Cancel("nope", new VersionBody { ExpectedVersion = 1 }), Is.TypeOf<NotFoundResult>());
            Assert.That(await controller.Operation("nope"), Is.TypeOf<NotFoundResult>());
        });
    }

    [Test]
    public async Task Forget_returns_409_when_the_version_advances_after_a_client_read()
    {
        var details = Body<TimeoutDetailsModel>(await controller.Get("t1"));
        await store.Ingest([Event(TimeoutEventType.Rescheduled, version: 2)]);

        var result = await controller.Forget("t1", new VersionBody { ExpectedVersion = details.Version });

        Assert.That(result, Is.TypeOf<ConflictObjectResult>());
        var conflict = Body<ConflictModel>(result);
        var items = Body<List<TimeoutItemModel>>(await controller.List(null, null, null, null, null));
        Assert.Multiple(() =>
        {
            Assert.That(conflict.Reason, Is.EqualTo("versionMismatch"));
            Assert.That(conflict.StoredVersion, Is.EqualTo(2));
            Assert.That(items.Single().Version, Is.EqualTo(2));
            Assert.That(dispatcher.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task Forget_returns_204_on_success_and_on_repeat_at_the_same_version()
    {
        var request = new VersionBody { ExpectedVersion = 1 };
        var first = await controller.Forget("t1", request);
        var repeated = await controller.Forget("t1", request);
        var unknown = await controller.Forget("nope", request);
        var items = Body<List<TimeoutItemModel>>(await controller.List(null, null, null, null, null));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.TypeOf<NoContentResult>());
            Assert.That(repeated, Is.TypeOf<NoContentResult>());
            Assert.That(unknown, Is.TypeOf<NotFoundResult>());
            Assert.That(items, Is.Empty);
            Assert.That(dispatcher.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task A_timeout_of_an_endpoint_that_takes_no_control_commands_cannot_be_managed_and_commands_answer_422()
    {
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "ro", controlCommands: false)]);

        var details = Body<TimeoutDetailsModel>(await controller.Get("ro"));
        var cancel = await controller.Cancel("ro", new VersionBody { ExpectedVersion = 1 });
        var reschedule = await controller.Reschedule("ro", new RescheduleBody { ExpectedVersion = 1, DueUtc = new DateTimeOffset(Now.AddDays(1)) });
        var trigger = await controller.Trigger("ro", new VersionBody { ExpectedVersion = 1 });

        Assert.Multiple(() =>
        {
            Assert.That(details.CanManage, Is.False);
            Assert.That(details.CannotManageReason, Is.EqualTo("This endpoint's persistence does not support remote changes"));
            Assert.That(cancel, Is.TypeOf<UnprocessableEntityObjectResult>());
            Assert.That(reschedule, Is.TypeOf<UnprocessableEntityObjectResult>());
            Assert.That(trigger, Is.TypeOf<UnprocessableEntityObjectResult>());
            Assert.That(Body<ConflictModel>(cancel).Reason, Is.EqualTo("controlCommandsUnsupported"));
            Assert.That(dispatcher.Sent, Is.Empty);
        });
    }

    [Test]
    public async Task An_endpoint_whose_instance_reports_no_control_commands_cannot_be_managed_until_a_later_message_says_otherwise()
    {
        await store.Ingest([Event(TimeoutEventType.EndpointStarted, host: "h9", sent: Now.AddMinutes(1), controlCommands: false)]);

        Assert.That(Body<TimeoutDetailsModel>(await controller.Get("t1")).CannotManageReason, Is.EqualTo("This endpoint's persistence does not support remote changes"));
        Assert.That(await controller.Cancel("t1", new VersionBody { ExpectedVersion = 1 }), Is.TypeOf<UnprocessableEntityObjectResult>());

        await store.Ingest([Event(TimeoutEventType.EndpointStarted, host: "h9", sent: Now.AddMinutes(2))]);

        Assert.That(Body<TimeoutDetailsModel>(await controller.Get("t1")).CanManage, Is.True);
    }

    [Test]
    public async Task Status_all_lists_active_and_finished_timeouts_with_their_status()
    {
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "c"), Event(TimeoutEventType.Canceled, timeoutId: "c"), Event(TimeoutEventType.Requested, timeoutId: "f"), Event(TimeoutEventType.Triggered, timeoutId: "f")]);

        var all = Body<List<TimeoutItemModel>>(await controller.List("all", null, null, null, null));
        var defaulted = Body<List<TimeoutItemModel>>(await controller.List(null, null, null, null, null));
        var pending = Body<List<TimeoutItemModel>>(await controller.List("pending", null, null, null, null));

        Assert.Multiple(() =>
        {
            Assert.That(all.ToDictionary(i => i.TimeoutId, i => i.Status), Is.EqualTo(new Dictionary<string, string> { ["t1"] = "pending", ["c"] = "canceled", ["f"] = "triggered" }));
            Assert.That(defaulted, Has.Count.EqualTo(3));
            Assert.That(pending.Select(i => i.TimeoutId), Is.EqualTo(new[] { "t1" }));
        });
    }

    sealed class ThrowingDispatcher : NServiceBus.Transport.IMessageDispatcher
    {
        public Task Dispatch(NServiceBus.Transport.TransportOperations outgoingMessages, NServiceBus.Transport.TransportTransaction transaction, System.Threading.CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("queue is gone");
    }

    [Test]
    public async Task Every_timeout_action_is_audited_with_the_user_the_timeout_and_the_request()
    {
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "r"), Event(TimeoutEventType.Requested, timeoutId: "g"), Event(TimeoutEventType.Requested, timeoutId: "f")]);

        await controller.Cancel("t1", new VersionBody { ExpectedVersion = 1 });
        await controller.Reschedule("r", new RescheduleBody { ExpectedVersion = 1, DueUtc = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero) });
        await controller.Trigger("g", new VersionBody { ExpectedVersion = 1 });
        await controller.Forget("f", new VersionBody { ExpectedVersion = 1 });

        Assert.That(auditLog.Operations, Is.EqualTo(new[]
        {
            new RecordingMessageActionAuditLog.OperationEntry(Alice, MessageActionKind.Delete, Permissions.TimeoutsManage, MessageActionScope.Single, "timeouts:cancel:t1", null, "request-1", true),
            new RecordingMessageActionAuditLog.OperationEntry(Alice, MessageActionKind.Edit, Permissions.TimeoutsManage, MessageActionScope.Single, "timeouts:reschedule:r=2030-01-02T03:04:05.0000000Z", null, "request-1", true),
            new RecordingMessageActionAuditLog.OperationEntry(Alice, MessageActionKind.Edit, Permissions.TimeoutsManage, MessageActionScope.Single, "timeouts:trigger:g", null, "request-1", true),
            new RecordingMessageActionAuditLog.OperationEntry(Alice, MessageActionKind.Delete, Permissions.TimeoutsManage, MessageActionScope.Single, "timeouts:forget:f", null, "request-1", true)
        }));
    }

    [Test]
    public async Task A_refused_timeout_action_is_audited_as_a_failure()
    {
        await controller.Cancel("t1", new VersionBody { ExpectedVersion = 5 });
        await controller.Cancel("nope", new VersionBody { ExpectedVersion = 1 });
        await controller.Reschedule("t1", new RescheduleBody { ExpectedVersion = 1 });
        await controller.Forget("t1", new VersionBody { ExpectedVersion = 4 });
        state.Dispatcher = null;
        await controller.Trigger("t1", new VersionBody { ExpectedVersion = 1 });

        Assert.Multiple(() =>
        {
            Assert.That(auditLog.Operations.Select(o => o.Resource), Is.EqualTo(new[] { "timeouts:cancel:t1", "timeouts:cancel:nope", "timeouts:reschedule:t1", "timeouts:forget:t1", "timeouts:trigger:t1" }));
            Assert.That(auditLog.Operations.Select(o => o.Success), Has.All.False);
        });
    }

    [Test]
    public async Task Reading_timeouts_is_not_audited()
    {
        await controller.List(null, null, null, null, null);
        await controller.Get("t1");
        await controller.History("t1");

        Assert.That(auditLog.Operations, Is.Empty);
    }
}
