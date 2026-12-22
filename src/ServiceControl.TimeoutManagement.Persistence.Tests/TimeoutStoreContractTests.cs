namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;
using static ServiceControl.TimeoutManagement.Tests.TestData;

/// <summary>
/// The behavior every storage implementation has to show. The in-memory store is the reference, and the relational stores run the
/// same tests against real databases.
/// </summary>
abstract class TimeoutStoreContractTests
{
    protected StoreHarness Harness { get; private set; }
    protected ITimeoutManagementStore Store => Harness.Store;
    protected IParkedMessageStore Parked => Harness.Parked;
    protected ITimeoutMaintenanceStore Maintenance => Harness.Maintenance;

    protected abstract Task<StoreHarness> CreateHarness();

    [SetUp]
    public async Task SetUp() => Harness = await CreateHarness();

    [TearDown]
    public async Task TearDown()
    {
        if (Harness is not null)
        {
            await Harness.DisposeAsync();
        }
    }

    static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    Task<TimeoutDetails> Get(string id = "t1") => Store.Get(id, Grace, Now);

    protected Task Ingest(params TimeoutEvent[] events) => Store.Ingest(events);

    // ------------------------------------------------------------------ the basic lifecycle

    [Test]
    public async Task A_requested_timeout_is_stored_with_its_details_and_payload()
    {
        var payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

        await Ingest(Event(TimeoutEventType.Requested, payload: payload, due: Now.AddHours(2)));

        var details = await Get();
        Assert.That(details, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(details.Summary.State, Is.EqualTo(TimeoutState.Pending));
            Assert.That(details.Summary.Version, Is.EqualTo(1));
            Assert.That(details.Summary.EndpointName, Is.EqualTo("Sales"));
            Assert.That(details.Summary.SagaType, Is.EqualTo("Sales.OrderSaga"));
            Assert.That(details.Summary.SagaId, Is.EqualTo("saga-1"));
            Assert.That(details.Summary.TimeoutType, Is.EqualTo("Sales.OrderTimedOut"));
            Assert.That(details.Summary.DueUtc, Is.EqualTo(Now.AddHours(2)));
            Assert.That(details.Summary.RequestedUtc, Is.EqualTo(Now));
            Assert.That(details.Summary.ControlQueue, Is.EqualTo("Sales.control"));
            Assert.That(details.CorrelationValue, Is.EqualTo("order-1"));
            Assert.That(details.Payload.ContentType, Is.EqualTo("application/json"));
            Assert.That(details.Payload.Bytes, Is.EqualTo(payload), "the payload is returned unchanged");
        });
    }

    [Test]
    public async Task A_large_binary_payload_round_trips()
    {
        var payload = new byte[1_500_000];
        new Random(7).NextBytes(payload);

        await Ingest(Event(TimeoutEventType.Requested, payload: payload));

        Assert.That((await Get()).Payload.Bytes, Is.EqualTo(payload));
    }

    [Test]
    public async Task A_reschedule_replaces_the_due_time_and_payload_and_raises_the_version()
    {
        await Ingest(Event(TimeoutEventType.Requested, due: Now.AddHours(1)));
        await Ingest(Event(TimeoutEventType.Rescheduled, version: 2, due: Now.AddHours(5), sent: Now.AddMinutes(1)));

        var details = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(details.Summary.Version, Is.EqualTo(2));
            Assert.That(details.Summary.DueUtc, Is.EqualTo(Now.AddHours(5)));
            Assert.That(Encoding.UTF8.GetString(details.Payload.Bytes), Is.EqualTo("{\"v\":2}"));
            Assert.That(details.Summary.LastChangedUtc, Is.EqualTo(Now.AddMinutes(1)));
            Assert.That(details.Summary.RequestedUtc, Is.EqualTo(Now));
        });
    }

    [TestCase(TimeoutEventType.Canceled, TimeoutState.Canceled)]
    [TestCase(TimeoutEventType.Triggered, TimeoutState.Triggered)]
    public async Task A_terminal_event_ends_the_timeout_and_keeps_it_for_lookup(TimeoutEventType terminal, TimeoutState state)
    {
        await Ingest(Event(TimeoutEventType.Requested));
        await Ingest(Event(terminal, sent: Now.AddMinutes(1)));

        Assert.Multiple(async () =>
        {
            Assert.That((await Get()).Summary.State, Is.EqualTo(state));
            Assert.That((await Store.List(Query(TimeoutStatusFilter.Pending))).Items, Is.Empty, "a terminal timeout is not pending");
            Assert.That((await Store.List(Query())).Items.Single().State, Is.EqualTo(state), "but the All list keeps it until retention");
        });
    }

    // ------------------------------------------------------------------ ordering and idempotency

    [Test]
    public async Task A_repeated_event_changes_nothing_and_adds_no_history()
    {
        var requested = Event(TimeoutEventType.Requested);

        await Ingest(requested);
        var second = await Store.Ingest([requested, requested]);

        Assert.Multiple(async () =>
        {
            Assert.That(await Store.GetHistory("t1"), Has.Count.EqualTo(1));
            Assert.That(second.HistoryAppended, Is.EqualTo(0));
            Assert.That(second.StateChanges, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task A_stale_reschedule_does_not_overwrite_a_newer_one()
    {
        await Ingest(Event(TimeoutEventType.Requested), Event(TimeoutEventType.Rescheduled, version: 3, due: Now.AddHours(9)));
        await Ingest(Event(TimeoutEventType.Rescheduled, version: 2, due: Now.AddHours(4)));

        var details = await Get();
        Assert.Multiple(async () =>
        {
            Assert.That(details.Summary.Version, Is.EqualTo(3));
            Assert.That(details.Summary.DueUtc, Is.EqualTo(Now.AddHours(9)));
            Assert.That((await Store.GetHistory("t1")).Select(h => h.Version), Is.EqualTo(new long[] { 1, 2, 3 }), "history keeps every event");
        });
    }

    [Test]
    public async Task Events_of_one_batch_in_the_wrong_order_end_in_the_same_state()
    {
        await Ingest(
            Event(TimeoutEventType.Rescheduled, version: 3, due: Now.AddHours(9)),
            Event(TimeoutEventType.Requested),
            Event(TimeoutEventType.Rescheduled, version: 2, due: Now.AddHours(4)));

        var details = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(details.Summary.Version, Is.EqualTo(3));
            Assert.That(details.Summary.DueUtc, Is.EqualTo(Now.AddHours(9)));
            Assert.That(details.Summary.RequestedUtc, Is.EqualTo(Now));
        });
    }

    [TestCase(TimeoutEventType.Canceled)]
    [TestCase(TimeoutEventType.Triggered)]
    public async Task A_late_request_does_not_bring_a_finished_timeout_back(TimeoutEventType terminal)
    {
        await Ingest(Event(terminal));
        await Ingest(Event(TimeoutEventType.Requested, sent: Now.AddMinutes(-5)));

        var details = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(details.Summary.State, Is.Not.EqualTo(TimeoutState.Pending));
            Assert.That(details.Summary.TimeoutType, Is.EqualTo("Sales.OrderTimedOut"), "the details of the late request still fill what was missing");
        });
    }

    [Test]
    public async Task A_terminal_event_wins_over_a_request_of_the_same_version_in_either_order()
    {
        await Ingest(Event(TimeoutEventType.Requested), Event(TimeoutEventType.Canceled));
        await Ingest(Event(TimeoutEventType.Canceled, timeoutId: "t2"), Event(TimeoutEventType.Requested, timeoutId: "t2"));

        Assert.Multiple(async () =>
        {
            Assert.That((await Get("t1")).Summary.State, Is.EqualTo(TimeoutState.Canceled));
            Assert.That((await Get("t2")).Summary.State, Is.EqualTo(TimeoutState.Canceled));
        });
    }

    [Test]
    public async Task The_first_terminal_event_wins_when_a_cancel_and_a_trigger_race()
    {
        await Ingest(Event(TimeoutEventType.Requested));
        await Ingest(Event(TimeoutEventType.Triggered));
        await Ingest(Event(TimeoutEventType.Canceled));

        Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.Triggered));
    }

    [Test]
    public async Task A_newer_version_after_a_cancel_shows_the_timeout_again()
    {
        await Ingest(Event(TimeoutEventType.Requested), Event(TimeoutEventType.Canceled));
        await Ingest(Event(TimeoutEventType.Rescheduled, version: 2));

        Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.Pending));
    }

    [Test]
    public async Task The_history_lists_every_event_in_version_order_and_unknown_timeouts_have_none()
    {
        await Ingest(Event(TimeoutEventType.Requested), Event(TimeoutEventType.Rescheduled, version: 2, sent: Now.AddMinutes(1)), Event(TimeoutEventType.Triggered, version: 2, sent: Now.AddMinutes(2)));

        var history = await Store.GetHistory("t1");

        Assert.Multiple(async () =>
        {
            Assert.That(history.Select(h => (h.EventType, h.Version)), Is.EqualTo(new[]
            {
                (TimeoutEventType.Requested, 1L), (TimeoutEventType.Rescheduled, 2L), (TimeoutEventType.Triggered, 2L)
            }));
            Assert.That(history[1].DueUtc, Is.EqualTo(Now.AddHours(1)));
            Assert.That(await Store.GetHistory("unknown"), Is.Null);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task What_only_the_request_carries_is_kept_whatever_the_arrival_order(bool sameBatch)
    {
        var request = Event(TimeoutEventType.Requested);
        var reschedule = Event(TimeoutEventType.Rescheduled, version: 2, due: Now.AddHours(5), sent: Now.AddMinutes(1));

        if (sameBatch)
        {
            await Ingest(reschedule, request);
        }
        else
        {
            await Ingest(reschedule);
            await Ingest(request);
        }

        var details = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(details.CorrelationValue, Is.EqualTo("order-1"));
            Assert.That(details.Summary.RequestedUtc, Is.EqualTo(Now));
            Assert.That(details.Summary.Version, Is.EqualTo(2));
            Assert.That(details.Summary.DueUtc, Is.EqualTo(Now.AddHours(5)), "the details of the newer version win");
        });
    }

    [Test]
    public async Task A_request_that_arrives_after_a_cancel_and_a_reschedule_still_supplies_the_correlation_value()
    {
        await Ingest(Event(TimeoutEventType.Canceled, version: 3));
        await Ingest(Event(TimeoutEventType.Rescheduled, version: 3, due: Now.AddHours(3)));
        await Ingest(Event(TimeoutEventType.Requested));

        var details = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(details.Summary.State, Is.EqualTo(TimeoutState.Canceled));
            Assert.That(details.CorrelationValue, Is.EqualTo("order-1"));
            Assert.That(details.Summary.DueUtc, Is.EqualTo(Now.AddHours(3)));
        });
    }

    [TestCase("timeoutNotFound")]
    [TestCase("sagaNotFound")]
    [TestCase("unsupported")]
    [TestCase("routingMissing")]
    [TestCase("versionMismatch")]
    public async Task A_rejection_without_a_known_version_settles_its_operation_and_changes_nothing_else(string reason)
    {
        await Ingest(Event(TimeoutEventType.Requested, timeoutId: "other"));
        await Ingest(Event(TimeoutEventType.Requested));
        await StartOperation("op-1");

        await Ingest(Event(TimeoutEventType.ChangeRejected, version: 0, operationId: "op-1", reason: reason, sent: Now.AddMinutes(1)));

        var operation = await Store.GetOperation("op-1");
        var history = await Store.GetHistory("t1");
        Assert.Multiple(async () =>
        {
            Assert.That(operation.Status, Is.EqualTo(TimeoutOperationStatus.Rejected));
            Assert.That(operation.Reason, Is.EqualTo(reason));
            Assert.That((await Get()).Summary.Version, Is.EqualTo(1), "version 0 takes no part in ordering");
            Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.Pending));
            Assert.That(history.Select(h => h.EventType), Is.EqualTo(new[] { TimeoutEventType.Requested, TimeoutEventType.ChangeRejected }), "the rejection follows the request in the history");
            Assert.That(history.Last().Version, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task A_rejection_of_a_timeout_ServiceControl_does_not_know_is_kept_in_the_history_and_settles_nothing_else()
    {
        await Ingest(Event(TimeoutEventType.ChangeRejected, timeoutId: "ghost", version: 0, operationId: "unknown-op", reason: "timeoutNotFound"));

        Assert.Multiple(async () =>
        {
            Assert.That(await Get("ghost"), Is.Null, "a rejection never creates a timeout");
            Assert.That((await Store.GetHistory("ghost")).Single().Reason, Is.EqualTo("timeoutNotFound"));
        });
    }

    [Test]
    public async Task The_all_list_holds_active_and_retained_finished_timeouts_but_not_forgotten_ones()
    {
        await Ingest(
            Event(TimeoutEventType.Requested, timeoutId: "pending"),
            Event(TimeoutEventType.Requested, timeoutId: "canceled"), Event(TimeoutEventType.Canceled, timeoutId: "canceled"),
            Event(TimeoutEventType.Requested, timeoutId: "fired"), Event(TimeoutEventType.Triggered, timeoutId: "fired"),
            Event(TimeoutEventType.Requested, timeoutId: "forgotten"));
        await Store.Forget("forgotten", 1, Now);

        var all = await Store.List(Query());
        var pending = await Store.List(Query(TimeoutStatusFilter.Pending));

        Assert.Multiple(() =>
        {
            Assert.That(all.Items.Select(i => i.TimeoutId), Is.EquivalentTo(new[] { "pending", "canceled", "fired" }));
            Assert.That(all.TotalCount, Is.EqualTo(3));
            Assert.That(pending.Items.Select(i => i.TimeoutId), Is.EqualTo(new[] { "pending" }));
        });
    }

    [Test]
    public async Task Any_order_and_batching_of_random_events_ends_where_the_reference_store_ends()
    {
        var random = new Random(2026);
        var events = new List<TimeoutEvent>();
        for (var i = 0; i < 30; i++)
        {
            var id = $"m{i:00}";
            var last = random.Next(1, 5);
            events.Add(Event(TimeoutEventType.Requested, timeoutId: id, sagaId: $"s{i % 6}", due: Now.AddHours(1)));
            for (var v = 2; v <= last; v++)
            {
                events.Add(Event(TimeoutEventType.Rescheduled, timeoutId: id, version: v, sagaId: $"s{i % 6}", due: Now.AddHours(v * 10), sent: Now.AddMinutes(v)));
            }

            var ending = random.Next(4);
            if (ending < 2)
            {
                events.Add(Event(ending == 0 ? TimeoutEventType.Canceled : TimeoutEventType.Triggered, timeoutId: id, version: last, sagaId: $"s{i % 6}", sent: Now.AddMinutes(9)));
            }
        }

        var reference = new ServiceControl.TimeoutManagement.Persistence.InMemory.InMemoryTimeoutManagementStore();
        await reference.Ingest(events);

        // Redelivered and shuffled, in batches that overlap.
        var shuffled = events.Concat(events.Take(40)).OrderBy(_ => random.Next()).ToArray();
        foreach (var chunk in shuffled.Chunk(17))
        {
            await Store.Ingest(chunk);
        }

        for (var i = 0; i < 30; i++)
        {
            var expected = await reference.Get($"m{i:00}", Grace, Now);
            var actual = await Get($"m{i:00}");
            Assert.That(actual.Summary with { PendingOperation = null }, Is.EqualTo(expected.Summary with { PendingOperation = null }), $"m{i:00}");
            Assert.That(actual.CorrelationValue, Is.EqualTo(expected.CorrelationValue), $"m{i:00}");
            Assert.That(actual.Payload.Bytes, Is.EqualTo(expected.Payload.Bytes), $"m{i:00}");
        }
    }

    // ------------------------------------------------------------------ sagas

    [Test]
    public async Task Saga_completion_ends_every_pending_timeout_of_the_saga_and_leaves_others()
    {
        await Ingest(
            Event(TimeoutEventType.Requested, timeoutId: "a1"),
            Event(TimeoutEventType.Requested, timeoutId: "a2"),
            Event(TimeoutEventType.Requested, timeoutId: "a3"),
            Event(TimeoutEventType.Requested, timeoutId: "b1", sagaId: "saga-2"),
            Event(TimeoutEventType.Canceled, timeoutId: "a3"));

        await Ingest(Event(TimeoutEventType.SagaCompleted, sent: Now.AddMinutes(1)));

        Assert.Multiple(async () =>
        {
            Assert.That((await Get("a1")).Summary.State, Is.EqualTo(TimeoutState.SagaCompleted));
            Assert.That((await Get("a2")).Summary.State, Is.EqualTo(TimeoutState.SagaCompleted));
            Assert.That((await Get("a3")).Summary.State, Is.EqualTo(TimeoutState.Canceled), "a finished timeout keeps its state");
            Assert.That((await Get("b1")).Summary.State, Is.EqualTo(TimeoutState.Pending));
            Assert.That((await Store.GetHistory("a1")).Select(h => h.EventType), Contains.Item(TimeoutEventType.SagaCompleted));
        });
    }

    [Test]
    public async Task A_request_that_arrives_after_its_saga_completed_adds_history_but_no_timeout()
    {
        await Ingest(Event(TimeoutEventType.SagaCompleted));

        await Ingest(Event(TimeoutEventType.Requested, timeoutId: "late"), Event(TimeoutEventType.Rescheduled, timeoutId: "late2", version: 2));

        Assert.Multiple(async () =>
        {
            Assert.That(await Get("late"), Is.Null);
            Assert.That(await Get("late2"), Is.Null);
            Assert.That(await Store.GetHistory("late"), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task A_request_and_the_completion_of_one_batch_end_as_a_completed_timeout()
    {
        await Ingest(Event(TimeoutEventType.Requested), Event(TimeoutEventType.SagaCompleted, sent: Now.AddMinutes(1)));

        Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.SagaCompleted));
    }

    [Test]
    public async Task A_completion_of_a_saga_of_another_endpoint_does_not_end_the_timeout()
    {
        await Ingest(Event(TimeoutEventType.Requested));

        await Ingest(Event(TimeoutEventType.SagaCompleted, endpoint: "Billing"));

        Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.Pending));
    }

    // ------------------------------------------------------------------ operations

    async Task<StartOperationResult> StartOperation(string id, long expectedVersion = 1, string timeoutId = "t1", TimeSpan? pendingTimeout = null, DateTime? now = null) =>
        await Store.StartOperation(new StartOperationRequest
        {
            OperationId = id,
            TimeoutId = timeoutId,
            ExpectedVersion = expectedVersion,
            Kind = TimeoutOperationKind.Cancel,
            NowUtc = now ?? Now,
            PendingOperationTimeout = pendingTimeout ?? TimeSpan.FromMinutes(5)
        });

    [Test]
    public async Task An_operation_starts_when_the_version_matches_and_is_pending_until_the_outcome_arrives()
    {
        await Ingest(Event(TimeoutEventType.Requested));

        var start = await StartOperation("op-1");

        Assert.Multiple(async () =>
        {
            Assert.That(start.Outcome, Is.EqualTo(StartOperationOutcome.Started));
            Assert.That(start.Timeout.Summary.ControlQueue, Is.EqualTo("Sales.control"));
            Assert.That((await Store.GetOperation("op-1")).Status, Is.EqualTo(TimeoutOperationStatus.Pending));
            Assert.That((await Get()).Summary.PendingOperation.OperationId, Is.EqualTo("op-1"));
            Assert.That((await Store.List(Query())).Items.Single().PendingOperation.OperationId, Is.EqualTo("op-1"));
        });

        await Ingest(Event(TimeoutEventType.Canceled, sent: Now.AddMinutes(1), operationId: "op-1"));

        Assert.Multiple(async () =>
        {
            Assert.That((await Store.GetOperation("op-1")).Status, Is.EqualTo(TimeoutOperationStatus.Succeeded));
            Assert.That((await Get()).Summary.PendingOperation, Is.Null);
        });
    }

    [Test]
    public async Task An_operation_with_another_version_unknown_timeout_or_finished_timeout_is_refused()
    {
        await Ingest(Event(TimeoutEventType.Requested), Event(TimeoutEventType.Requested, timeoutId: "done"), Event(TimeoutEventType.Canceled, timeoutId: "done"));

        var mismatch = await StartOperation("op-1", expectedVersion: 7);
        var unknown = await StartOperation("op-2", timeoutId: "nope");
        var finished = await StartOperation("op-3", timeoutId: "done");

        Assert.Multiple(async () =>
        {
            Assert.That(mismatch.Outcome, Is.EqualTo(StartOperationOutcome.VersionMismatch));
            Assert.That(mismatch.StoredVersion, Is.EqualTo(1));
            Assert.That(unknown.Outcome, Is.EqualTo(StartOperationOutcome.NotFound));
            Assert.That(finished.Outcome, Is.EqualTo(StartOperationOutcome.NotPending));
            Assert.That(await Store.GetOperation("op-1"), Is.Null);
        });
    }

    [Test]
    public async Task A_pending_operation_blocks_another_until_it_times_out()
    {
        await Ingest(Event(TimeoutEventType.Requested));
        await StartOperation("op-1");

        var blocked = await StartOperation("op-2", now: Now.AddMinutes(1));
        var afterTimeout = await StartOperation("op-3", now: Now.AddMinutes(10));

        Assert.Multiple(() =>
        {
            Assert.That(blocked.Outcome, Is.EqualTo(StartOperationOutcome.OperationPending));
            Assert.That(afterTimeout.Outcome, Is.EqualTo(StartOperationOutcome.Started));
        });
    }

    [Test]
    public async Task A_change_rejection_settles_the_operation_and_never_changes_the_timeout()
    {
        await Ingest(Event(TimeoutEventType.Requested));
        await StartOperation("op-1");

        await Ingest(Event(TimeoutEventType.ChangeRejected, version: 1, operationId: "op-1", reason: "versionMismatch", sent: Now.AddMinutes(1)));

        var operation = await Store.GetOperation("op-1");
        var history = await Store.GetHistory("t1");
        Assert.Multiple(async () =>
        {
            Assert.That(operation.Status, Is.EqualTo(TimeoutOperationStatus.Rejected));
            Assert.That(operation.Reason, Is.EqualTo("versionMismatch"));
            Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.Pending));
            Assert.That((await Get()).Summary.Version, Is.EqualTo(1));
            Assert.That(history.Last().EventType, Is.EqualTo(TimeoutEventType.ChangeRejected));
            Assert.That(history.Last().Reason, Is.EqualTo("versionMismatch"));
            Assert.That(history.Last().OperationId, Is.EqualTo("op-1"));
        });
    }

    [Test]
    public async Task A_stale_outcome_event_still_settles_its_operation()
    {
        await Ingest(Event(TimeoutEventType.Requested), Event(TimeoutEventType.Rescheduled, version: 3));
        await StartOperation("op-1", expectedVersion: 3);

        await Ingest(Event(TimeoutEventType.Rescheduled, version: 2, operationId: "op-1"));

        Assert.That((await Store.GetOperation("op-1")).Status, Is.EqualTo(TimeoutOperationStatus.Succeeded));
    }

    [Test]
    public async Task Two_rejections_for_one_version_from_two_operations_are_two_history_entries()
    {
        await Ingest(Event(TimeoutEventType.Requested));

        await Ingest(
            Event(TimeoutEventType.ChangeRejected, operationId: "op-1", reason: "timeoutNotFound"),
            Event(TimeoutEventType.ChangeRejected, operationId: "op-2", reason: "versionMismatch"));

        Assert.That((await Store.GetHistory("t1")).Count(h => h.EventType == TimeoutEventType.ChangeRejected), Is.EqualTo(2));
    }

    [Test]
    public async Task A_rejected_dispatch_settles_the_operation_once()
    {
        await Ingest(Event(TimeoutEventType.Requested));
        await StartOperation("op-1");

        await Store.RejectOperation("op-1", "dispatchFailed", Now.AddMinutes(1));
        await Ingest(Event(TimeoutEventType.Canceled, operationId: "op-1"));

        var operation = await Store.GetOperation("op-1");
        Assert.Multiple(() =>
        {
            Assert.That(operation.Status, Is.EqualTo(TimeoutOperationStatus.Rejected));
            Assert.That(operation.Reason, Is.EqualTo("dispatchFailed"));
        });
    }

    [Test]
    public async Task Forget_hides_the_timeout_until_a_higher_version_arrives()
    {
        await Ingest(Event(TimeoutEventType.Requested));

        Assert.That(await Store.Forget("t1", 1, Now), Is.True);
        Assert.That(await Store.Forget("t1", 1, Now), Is.False, "forgetting twice changes nothing");
        Assert.That(await Store.Forget("unknown", 1, Now), Is.False);
        Assert.That((await Store.List(Query())).Items, Is.Empty);

        await Ingest(Event(TimeoutEventType.Requested));
        Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.Forgotten), "a repeat of an old event does not show it again");

        await Ingest(Event(TimeoutEventType.Rescheduled, version: 2));
        Assert.That((await Store.List(Query())).Items, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Forget_with_a_stale_version_leaves_the_newer_timeout_visible_and_unchanged()
    {
        await Ingest(Event(TimeoutEventType.Requested));
        var expectedVersion = (await Get()).Summary.Version;
        await Ingest(Event(TimeoutEventType.Rescheduled, version: 2, due: Now.AddHours(5), sent: Now.AddMinutes(1)));
        var current = await Get();

        var changed = await Store.Forget("t1", expectedVersion, Now.AddMinutes(2));
        var listed = await Store.List(Query());
        var after = await Get();

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.False);
            Assert.That(listed.Items, Is.EqualTo(new[] { current.Summary }));
            Assert.That(after.Summary, Is.EqualTo(current.Summary));
            Assert.That(after.Payload.Bytes, Is.EqualTo(current.Payload.Bytes));
        });
    }

    // ------------------------------------------------------------------ queries

    TimeoutListQuery Query(TimeoutStatusFilter status = TimeoutStatusFilter.All, Func<TimeoutListQuery, TimeoutListQuery> change = null)
    {
        var query = new TimeoutListQuery { Status = status, NowUtc = Now, OverdueGracePeriod = Grace };
        return change?.Invoke(query) ?? query;
    }

    [Test]
    public async Task Overdue_is_computed_at_query_time_from_the_grace_period()
    {
        await Ingest(
            Event(TimeoutEventType.Requested, timeoutId: "future", due: Now.AddHours(1)),
            Event(TimeoutEventType.Requested, timeoutId: "recent", due: Now.AddMinutes(-2)),
            Event(TimeoutEventType.Requested, timeoutId: "overdue", due: Now.AddMinutes(-30)));

        var pending = await Store.List(Query(TimeoutStatusFilter.Pending));
        var overdue = await Store.List(Query(TimeoutStatusFilter.Overdue));
        var all = await Store.List(Query());
        var later = await Store.List(Query(TimeoutStatusFilter.Overdue, q => q with { NowUtc = Now.AddHours(2) }));

        Assert.Multiple(() =>
        {
            Assert.That(pending.Items.Select(i => i.TimeoutId), Is.EquivalentTo(new[] { "future", "recent" }));
            Assert.That(overdue.Items.Select(i => i.TimeoutId), Is.EqualTo(new[] { "overdue" }));
            Assert.That(all.TotalCount, Is.EqualTo(3));
            Assert.That(later.TotalCount, Is.EqualTo(3), "nothing was written, so time alone made them overdue");
        });
    }

    [Test]
    public async Task Failed_timeouts_are_the_ones_the_caller_names_and_are_neither_pending_nor_overdue()
    {
        await Ingest(Event(TimeoutEventType.Requested, timeoutId: "ok"), Event(TimeoutEventType.Requested, timeoutId: "bad", due: Now.AddMinutes(-30)));

        var failed = await Store.List(Query(TimeoutStatusFilter.Failed, q => q with { FailedTimeoutIds = ["bad"] }));
        var overdue = await Store.List(Query(TimeoutStatusFilter.Overdue, q => q with { FailedTimeoutIds = ["bad"] }));
        var pending = await Store.List(Query(TimeoutStatusFilter.Pending, q => q with { FailedTimeoutIds = ["bad"] }));

        Assert.Multiple(() =>
        {
            Assert.That(failed.Items.Select(i => i.TimeoutId), Is.EqualTo(new[] { "bad" }));
            Assert.That(overdue.Items, Is.Empty);
            Assert.That(pending.Items.Select(i => i.TimeoutId), Is.EqualTo(new[] { "ok" }));
        });
    }

    [Test]
    public async Task The_list_filters_by_endpoint_saga_type_and_timeout_type()
    {
        await Ingest(
            Event(TimeoutEventType.Requested, timeoutId: "a", endpoint: "Sales", timeoutType: "T1"),
            Event(TimeoutEventType.Requested, timeoutId: "b", endpoint: "Billing", timeoutType: "T1"),
            Event(TimeoutEventType.Requested, timeoutId: "c", endpoint: "Billing", timeoutType: "T2"));

        Assert.Multiple(async () =>
        {
            Assert.That((await Store.List(Query(change: q => q with { Endpoint = "Billing" }))).Items.Select(i => i.TimeoutId), Is.EquivalentTo(new[] { "b", "c" }));
            Assert.That((await Store.List(Query(change: q => q with { TimeoutType = "T2" }))).Items.Select(i => i.TimeoutId), Is.EqualTo(new[] { "c" }));
            Assert.That((await Store.List(Query(change: q => q with { SagaType = "Sales.OrderSaga" }))).TotalCount, Is.EqualTo(3));
            Assert.That((await Store.List(Query(change: q => q with { SagaType = "Other" }))).TotalCount, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task The_list_pages_in_a_stable_order_and_reports_the_total()
    {
        await Ingest([.. Enumerable.Range(0, 25).Select(i => Event(TimeoutEventType.Requested, timeoutId: $"t{i:00}", due: Now.AddHours(1 + (i % 5))))]);

        var seen = new List<string>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await Store.List(Query(change: q => q with { Page = page, PerPage = 10 }));
            Assert.That(result.TotalCount, Is.EqualTo(25));
            seen.AddRange(result.Items.Select(i => i.TimeoutId));
        }

        var descending = await Store.List(Query(change: q => q with { Descending = true, PerPage = 3 }));

        Assert.Multiple(() =>
        {
            Assert.That(seen, Has.Count.EqualTo(25));
            Assert.That(seen.Distinct().Count(), Is.EqualTo(25), "no timeout repeats or goes missing across pages");
            Assert.That(descending.Items.Select(i => i.DueUtc), Is.Ordered.Descending);
        });
    }

    [Test]
    public async Task Groups_count_pending_and_overdue_by_endpoint_and_saga_type()
    {
        await Ingest(
            Event(TimeoutEventType.Requested, timeoutId: "a", endpoint: "Sales", due: Now.AddHours(1)),
            Event(TimeoutEventType.Requested, timeoutId: "b", endpoint: "Sales", due: Now.AddHours(-1)),
            Event(TimeoutEventType.Requested, timeoutId: "c", endpoint: "Billing"),
            Event(TimeoutEventType.Requested, timeoutId: "d", endpoint: "Billing"),
            Event(TimeoutEventType.Canceled, timeoutId: "d", endpoint: "Billing"));

        var byEndpoint = await Store.GetGroups(TimeoutGroupBy.Endpoint, Now, Grace);
        var bySaga = await Store.GetGroups(TimeoutGroupBy.SagaType, Now, Grace);

        Assert.Multiple(() =>
        {
            Assert.That(byEndpoint.Select(g => (g.Key, g.Pending, g.Overdue)), Is.EqualTo(new[] { ("Billing", 1, 0), ("Sales", 1, 1) }));
            Assert.That(bySaga.Single().Total, Is.EqualTo(3));
        });
    }

    // ------------------------------------------------------------------ endpoint instances

    [Test]
    public async Task The_lowest_protocol_version_of_the_instances_of_an_endpoint_decides()
    {
        await Ingest(
            Event(TimeoutEventType.Requested, host: "h1", minor: 2),
            Event(TimeoutEventType.Requested, timeoutId: "t2", host: "h2", minor: 0),
            Event(TimeoutEventType.Requested, timeoutId: "t3", host: "h3", endpoint: "Billing", minor: 5));

        Assert.Multiple(async () =>
        {
            Assert.That(await Store.GetEndpointProtocol("Sales"), Is.EqualTo(new EndpointProtocolInfo("Sales", 1, 0, 2)));
            Assert.That(await Store.GetEndpointProtocol("Billing"), Is.EqualTo(new EndpointProtocolInfo("Billing", 1, 5, 1)));
            Assert.That(await Store.GetEndpointProtocol("Nobody"), Is.Null);
        });
    }

    [Test]
    public async Task An_instance_keeps_the_version_of_the_message_sent_last_whatever_arrived_last()
    {
        await Ingest(Event(TimeoutEventType.EndpointStarted, host: "h1", minor: 3, sent: Now));
        await Ingest(Event(TimeoutEventType.EndpointStarted, host: "h1", minor: 1, sent: Now.AddMinutes(-10)));

        Assert.That((await Store.GetEndpointProtocol("Sales")).Minor, Is.EqualTo(3), "an older message does not downgrade the instance");

        await Ingest(Event(TimeoutEventType.EndpointStarted, host: "h1", minor: 0, sent: Now.AddMinutes(10)));

        Assert.That((await Store.GetEndpointProtocol("Sales")).Minor, Is.EqualTo(0), "a rollback is seen through its later message");
    }

    [Test]
    public async Task A_timeout_of_an_endpoint_without_control_commands_says_so_until_a_newer_event_says_otherwise()
    {
        await Ingest(Event(TimeoutEventType.Requested, controlCommands: false));

        var first = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(first.Summary.ControlCommands, Is.False);
            Assert.That(first.Summary.ControlQueue, Is.Null);
        });

        await Ingest(Event(TimeoutEventType.Rescheduled, version: 2));

        var second = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(second.Summary.ControlCommands, Is.True);
            Assert.That(second.Summary.ControlQueue, Is.EqualTo("Sales.control"));
        });

        await Ingest(Event(TimeoutEventType.Requested, controlCommands: false));
        Assert.That((await Get()).Summary.ControlCommands, Is.True, "a stale event does not take management away again");
    }

    [Test]
    public async Task An_endpoint_takes_control_commands_only_while_every_instance_says_so_and_a_later_true_enables_it_again()
    {
        await Ingest(
            Event(TimeoutEventType.EndpointStarted, host: "h1", sent: Now, controlCommands: false),
            Event(TimeoutEventType.EndpointStarted, host: "h2", sent: Now));

        Assert.That((await Store.GetEndpointProtocol("Sales")).ControlCommands, Is.False);

        await Ingest(Event(TimeoutEventType.EndpointStarted, host: "h1", sent: Now.AddMinutes(-5)));
        Assert.That((await Store.GetEndpointProtocol("Sales")).ControlCommands, Is.False, "an older message does not change it");

        await Ingest(Event(TimeoutEventType.EndpointStarted, host: "h1", sent: Now.AddMinutes(5)));
        Assert.That((await Store.GetEndpointProtocol("Sales")).ControlCommands, Is.True, "the heartbeat of a later true value enables management");
    }

    // ------------------------------------------------------------------ parking

    ParkedMessage Park(string text, DateTime? received = null, string endpoint = "Sales") => new()
    {
        ReceivedUtc = received ?? Now,
        Reason = ParkReason.UnknownMajorVersion,
        Protocol = "saga-timeouts/2.0",
        MessageType = "X",
        EndpointName = endpoint,
        Headers = new Dictionary<string, string> { ["a"] = "b" },
        Body = Encoding.UTF8.GetBytes(text)
    };

    [Test]
    public async Task Parked_messages_come_back_raw_in_the_order_received_and_can_be_removed()
    {
        var limits = new ParkingLimits(10_000_000, TimeSpan.FromDays(30));
        await Parked.Park(Park("first"), limits, Now);
        await Parked.Park(Park("second"), limits, Now);
        await Parked.Park(Park("third", endpoint: "Billing"), limits, Now);

        var all = await Parked.Get(0, 10);
        var summary = await Parked.GetSummary();
        await Parked.Remove([all[0].Seq, all[1].Seq]);

        Assert.Multiple(async () =>
        {
            Assert.That(all.Select(p => Encoding.UTF8.GetString(p.Body)), Is.EqualTo(new[] { "first", "second", "third" }));
            Assert.That(all[0].Headers["a"], Is.EqualTo("b"));
            Assert.That(all[0].Protocol, Is.EqualTo("saga-timeouts/2.0"));
            Assert.That(summary.Count, Is.EqualTo(3));
            Assert.That(summary.Endpoints.Single(e => e.EndpointName == "Sales").Count, Is.EqualTo(2));
            Assert.That((await Parked.Get(0, 10)).Select(p => Encoding.UTF8.GetString(p.Body)), Is.EqualTo(new[] { "third" }));
            Assert.That((await Parked.Get(all[2].Seq - 1, 10)).Count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Parking_leaves_the_size_limit_to_retention_which_drops_the_oldest_messages_and_counts_the_drops()
    {
        var limits = new ParkingLimits(3000, TimeSpan.FromDays(30));
        var droppedWhileParking = 0;

        for (var i = 0; i < 8; i++)
        {
            droppedWhileParking += await Parked.Park(Park(new string((char)('a' + i), 1000)), limits, Now);
        }

        var beforeRetention = await Parked.GetSummary();
        var retention = await Maintenance.RunRetention(Policy(Now) with { Parking = limits });
        var summary = await Parked.GetSummary();
        var remaining = await Parked.Get(0, 100);
        Assert.Multiple(() =>
        {
            Assert.That(droppedWhileParking, Is.Zero);
            Assert.That(beforeRetention.Count, Is.EqualTo(8));
            Assert.That(beforeRetention.DroppedTotal, Is.Zero);
            Assert.That(summary.Bytes, Is.EqualTo(3000));
            Assert.That(retention.ParkedDropped, Is.EqualTo(5));
            Assert.That(summary.DroppedTotal, Is.EqualTo(retention.ParkedDropped));
            Assert.That(remaining.Select(p => Encoding.UTF8.GetString(p.Body)[0]), Is.EqualTo(new[] { 'f', 'g', 'h' }));
        });
    }

    [Test]
    public async Task Retention_keeps_the_newest_parked_message_even_when_it_alone_is_over_the_size_limit()
    {
        var limits = new ParkingLimits(100, TimeSpan.FromDays(30));
        await Parked.Park(Park(new string('x', 5000)), limits, Now);

        var retention = await Maintenance.RunRetention(Policy(Now) with { Parking = limits });

        var summary = await Parked.GetSummary();
        Assert.Multiple(() =>
        {
            Assert.That(retention.ParkedDropped, Is.Zero);
            Assert.That(summary.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Retention_drops_parked_messages_older_than_the_age_limit()
    {
        var parkingLimits = new ParkingLimits(10_000_000, TimeSpan.FromDays(30));
        await Parked.Park(Park("old", received: Now.AddDays(-5)), parkingLimits, Now.AddDays(-5));
        await Parked.Park(Park("new"), parkingLimits, Now);

        var retention = await Maintenance.RunRetention(Policy(Now) with { Parking = new ParkingLimits(10_000_000, TimeSpan.FromDays(2)) });

        var summary = await Parked.GetSummary();
        Assert.Multiple(() =>
        {
            Assert.That(retention.ParkedDropped, Is.EqualTo(1));
            Assert.That(summary.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Parking_drops_messages_older_than_the_age_limit()
    {
        var limits = new ParkingLimits(10_000_000, TimeSpan.FromDays(2));
        await Parked.Park(Park("old", received: Now.AddDays(-5)), limits, Now.AddDays(-5));

        var dropped = await Parked.Park(Park("new"), limits, Now);

        Assert.Multiple(async () =>
        {
            Assert.That(dropped, Is.EqualTo(1));
            Assert.That((await Parked.GetSummary()).Count, Is.EqualTo(1));
        });
    }

    // ------------------------------------------------------------------ leases and retention

    [Test]
    public async Task A_lease_belongs_to_one_owner_until_it_expires_or_is_released()
    {
        var minute = TimeSpan.FromMinutes(1);

        Assert.Multiple(async () =>
        {
            Assert.That(await Maintenance.TryAcquireLease("job", "a", minute, Now), Is.True);
            Assert.That(await Maintenance.TryAcquireLease("job", "b", minute, Now.AddSeconds(30)), Is.False);
            Assert.That(await Maintenance.TryAcquireLease("job", "a", minute, Now.AddSeconds(30)), Is.True, "the owner extends its lease");
            Assert.That(await Maintenance.TryAcquireLease("job", "b", minute, Now.AddSeconds(80)), Is.False, "the extension holds");
            Assert.That(await Maintenance.TryAcquireLease("job", "b", minute, Now.AddSeconds(200)), Is.True, "an expired lease is taken over");
            Assert.That(await Maintenance.TryAcquireLease("other", "a", minute, Now), Is.True, "leases are independent");
        });

        await Maintenance.ReleaseLease("job", "a");
        Assert.That(await Maintenance.TryAcquireLease("job", "c", minute, Now.AddSeconds(201)), Is.False, "only the owner releases");
        await Maintenance.ReleaseLease("job", "b");
        Assert.That(await Maintenance.TryAcquireLease("job", "c", minute, Now.AddSeconds(201)), Is.True);
    }

    [Test]
    public async Task Only_one_of_many_hosts_wins_a_lease_they_ask_for_at_once()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Maintenance.TryAcquireLease("race", $"host-{i}", TimeSpan.FromMinutes(1), Now)));

        Assert.That(results.Count(r => r), Is.EqualTo(1));
    }

    RetentionPolicy Policy(DateTime now, int batchSize = 5000) => new()
    {
        NowUtc = now,
        HistoryRetention = TimeSpan.FromDays(14),
        TerminalRetention = TimeSpan.FromDays(7),
        TombstoneRetention = TimeSpan.FromDays(30),
        OperationRetention = TimeSpan.FromDays(14),
        InstanceRetention = TimeSpan.FromDays(30),
        Parking = new ParkingLimits(10_000_000, TimeSpan.FromDays(30)),
        BatchSize = batchSize
    };

    [Test]
    public async Task Retention_removes_expired_history_and_finished_timeouts_and_keeps_the_rest()
    {
        var old = Now.AddDays(-40);
        await Ingest(
            Event(TimeoutEventType.Requested, timeoutId: "old-done", sent: old, received: old),
            Event(TimeoutEventType.Canceled, timeoutId: "old-done", sent: old, received: old),
            Event(TimeoutEventType.Requested, timeoutId: "old-pending", sent: old, received: old, due: old.AddHours(1)),
            Event(TimeoutEventType.Requested, timeoutId: "fresh", sent: Now, received: Now),
            Event(TimeoutEventType.Requested, timeoutId: "fresh-done", sent: Now.AddDays(-3), received: Now.AddDays(-3)),
            Event(TimeoutEventType.Canceled, timeoutId: "fresh-done", sent: Now.AddDays(-3), received: Now.AddDays(-3)));

        RetentionResult last;
        var history = 0;
        var terminal = 0;
        do
        {
            last = await Maintenance.RunRetention(Policy(Now));
            history += last.HistoryDeleted;
            terminal += last.TerminalTimeoutsDeleted;
        } while (last.MoreWork);

        Assert.Multiple(async () =>
        {
            Assert.That(await Get("old-done"), Is.Null, "a finished timeout past terminal retention is deleted");
            Assert.That(await Get("old-pending"), Is.Not.Null, "a pending timeout is never deleted by retention");
            Assert.That(await Get("fresh"), Is.Not.Null);
            Assert.That(await Get("fresh-done"), Is.Not.Null, "a finished timeout inside the retention is kept");
            Assert.That(terminal, Is.EqualTo(1));
            Assert.That(await Store.GetHistory("old-done"), Is.Null, "nothing is left of the timeout");
            Assert.That(await Store.GetHistory("fresh"), Has.Count.EqualTo(1));
            Assert.That(await Store.GetHistory("fresh-done"), Has.Count.EqualTo(2));
            Assert.That(history, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Retention_works_in_bounded_batches_and_says_when_there_is_more()
    {
        var old = Now.AddDays(-40);
        await Ingest([.. Enumerable.Range(0, 12).Select(i => Event(TimeoutEventType.Requested, timeoutId: $"old{i}", sent: old, received: old))]);

        var first = await Maintenance.RunRetention(Policy(Now, batchSize: 5));

        // A partitioned store removes whole days at once, so it can finish in one step.
        if (first.MoreWork)
        {
            RetentionResult next;
            var removed = first.HistoryDeleted;
            do
            {
                next = await Maintenance.RunRetention(Policy(Now, batchSize: 5));
                removed += next.HistoryDeleted;
            } while (next.MoreWork);

            Assert.That(removed, Is.EqualTo(12));
        }

        Assert.That(first.HistoryDeleted, Is.GreaterThan(0));
        Assert.That((await Maintenance.RunRetention(Policy(Now))).HistoryDeleted, Is.EqualTo(0));
    }

    [Test]
    public async Task Retention_removes_expired_tombstones_operations_and_instances()
    {
        var old = Now.AddDays(-60);
        await Ingest(
            Event(TimeoutEventType.Requested, timeoutId: "a", sent: old, received: old, host: "old-host"),
            Event(TimeoutEventType.SagaCompleted, sagaId: "saga-9", sent: old, received: old, host: "old-host"));

        await Maintenance.RunRetention(Policy(Now));

        // The tombstone is gone, so a request for the saga is no longer late.
        await Ingest(Event(TimeoutEventType.Requested, timeoutId: "again", sagaId: "saga-9"));

        Assert.Multiple(async () =>
        {
            Assert.That(await Get("again"), Is.Not.Null);
            Assert.That(await Store.GetEndpointProtocol("Sales"), Is.Not.Null.And.Property("InstanceCount").EqualTo(1), "the old instance went and the new one was seen");
        });
    }

    // ------------------------------------------------------------------ parked messages and retention

    static readonly ParkingLimits SixtyDays = new(10_000_000, TimeSpan.FromDays(60));

    ParkedMessage ParkedAt(DateTime received, DateTime? sent = null) => Park("request", received) with { SentUtc = sent };

    Task ParkAt(DateTime received, DateTime? sent = null) => Parked.Park(ParkedAt(received, sent), SixtyDays, received);

    // The terminal event of t1 arrived 9 days ago, so it is past the terminal retention of 7 days. A request that is parked since 10 days
    // may have been sent before it.
    [TestCase(-10, null, true, TestName = "Retention_keeps_a_finished_timeout_that_a_parked_message_received_before_it_may_precede")]
    [TestCase(-9, null, true, TestName = "Retention_keeps_a_finished_timeout_that_a_parked_message_received_at_the_same_time_may_precede")]
    [TestCase(-1, -10, true, TestName = "Retention_keeps_a_finished_timeout_that_a_parked_message_sent_before_it_may_precede_even_when_received_later")]
    [TestCase(-1, -400, true, TestName = "Retention_keeps_a_finished_timeout_that_a_parked_message_with_an_old_send_time_may_precede_within_the_parking_age")]
    [TestCase(-10, 5, true, TestName = "Retention_does_not_take_a_send_time_after_the_receive_time_as_newer")]
    [TestCase(-1, null, false, TestName = "Retention_deletes_a_finished_timeout_when_a_parked_message_without_a_send_time_is_newer")]
    [TestCase(-1, -1, false, TestName = "Retention_deletes_a_finished_timeout_when_newer_traffic_is_parked")]
    [TestCase(-8, -8, false, TestName = "Retention_deletes_a_finished_timeout_when_a_parked_message_is_newer_by_receive_and_send_time")]
    public async Task Retention_keeps_a_finished_timeout_only_while_a_parked_message_is_not_newer(int receivedDays, int? sentDays, bool kept)
    {
        await Ingest(Event(TimeoutEventType.Canceled, sent: Now.AddDays(-9), received: Now.AddDays(-9)));
        await ParkAt(Now.AddDays(receivedDays), sentDays is { } d ? Now.AddDays(d) : null);

        await Maintenance.RunRetention(Policy(Now) with { Parking = SixtyDays });

        Assert.That(await Get(), kept ? Is.Not.Null : Is.Null);
    }

    // The saga completed 40 days ago, so its tombstone is past the tombstone retention of 30 days.
    [TestCase(-45, null, true)]
    [TestCase(-40, null, true)]
    [TestCase(-5, -45, true)]
    [TestCase(-5, -400, true)]
    [TestCase(-35, null, false)]
    [TestCase(-5, null, false)]
    public async Task Retention_keeps_a_saga_tombstone_only_while_a_parked_message_is_not_newer(int receivedDays, int? sentDays, bool kept)
    {
        await Ingest(Event(TimeoutEventType.SagaCompleted, sagaId: "saga-9", sent: Now.AddDays(-40), received: Now.AddDays(-40)));
        await ParkAt(Now.AddDays(receivedDays), sentDays is { } d ? Now.AddDays(d) : null);

        await Maintenance.RunRetention(Policy(Now) with { Parking = SixtyDays });
        await Ingest(Event(TimeoutEventType.Requested, timeoutId: "late", sagaId: "saga-9"));

        Assert.That(await Get("late"), kept ? Is.Null : Is.Not.Null, "a request is late while the tombstone exists");
    }

    [Test]
    public async Task Retention_does_not_hold_back_for_a_parked_message_that_expired()
    {
        await Ingest(Event(TimeoutEventType.Canceled, sent: Now.AddDays(-9), received: Now.AddDays(-9)));
        await ParkAt(Now.AddDays(-31));

        var result = await Maintenance.RunRetention(Policy(Now));

        Assert.Multiple(async () =>
        {
            Assert.That(result.ParkedDropped, Is.EqualTo(1));
            Assert.That(await Get(), Is.Null);
        });
    }

    // A sender clock that is far in the past, or a stream of unsupported messages, can only hold a row until its terminal or creation time
    // plus Parking/MaxAge. The finished timeout is created 9 days before Now and the tombstone 40 days before, so with 60 days they go
    // on day 51 and day 20 after Now. Every day a new message arrives that was sent a year earlier.
    [TestCase(false, -9, 51, TestName = "Continuous parked arrivals with old send times hold a finished timeout only until the parking age after its terminal time")]
    [TestCase(true, -40, 20, TestName = "Continuous parked arrivals with old send times hold a saga tombstone only until the parking age after its creation")]
    public async Task Parked_arrivals_with_old_send_times_hold_a_row_only_until_the_parking_age_after_its_creation(bool tombstone, int createdDays, int lastHeldDay)
    {
        var created = Now.AddDays(createdDays);
        await Ingest(tombstone
            ? Event(TimeoutEventType.SagaCompleted, sagaId: "saga-9", sent: created, received: created)
            : Event(TimeoutEventType.Canceled, sent: created, received: created));

        async Task<bool> Kept(int day)
        {
            if (!tombstone)
            {
                return await Get() is not null;
            }

            await Ingest(Event(TimeoutEventType.Requested, timeoutId: $"probe-{day}", sagaId: "saga-9"));
            return await Get($"probe-{day}") is null;
        }

        for (var day = 0; day <= lastHeldDay + 3; day++)
        {
            var now = Now.AddDays(day);
            await Parked.Park(ParkedAt(now, now.AddDays(-365)), SixtyDays, now);
            await Maintenance.RunRetention(Policy(now) with { Parking = SixtyDays });

            if (day == lastHeldDay)
            {
                Assert.That(await Kept(day), Is.True, "the message that is received now holds the row until the parking age has passed since its creation");
            }

            if (day == lastHeldDay + 3)
            {
                Assert.That(await Kept(day), Is.False, "new parked messages do not extend the hold");
            }
        }

        Assert.That((await Parked.GetSummary()).Count, Is.GreaterThan(0), "unsupported traffic is still parked");
    }

    [Test]
    public async Task A_parked_message_with_an_old_send_time_does_not_hold_a_row_that_is_older_than_the_parking_age()
    {
        await Ingest(Event(TimeoutEventType.Canceled, sent: Now.AddDays(-61), received: Now.AddDays(-61)));
        await ParkAt(Now.AddDays(-1), Now.AddDays(-400));

        await Maintenance.RunRetention(Policy(Now) with { Parking = SixtyDays });

        Assert.That(await Get(), Is.Null);
    }

    [Test]
    public async Task Retention_that_is_longer_than_the_parking_age_is_not_shortened_by_parked_messages()
    {
        await Ingest(Event(TimeoutEventType.Canceled, sent: Now.AddDays(-80), received: Now.AddDays(-80)));
        await ParkAt(Now.AddDays(-1), Now.AddDays(-365));

        await Maintenance.RunRetention(Policy(Now) with { TerminalRetention = TimeSpan.FromDays(90), Parking = SixtyDays });

        Assert.That(await Get(), Is.Not.Null);
    }

    [Test]
    public async Task A_replayed_request_meets_the_finished_timeout_that_retention_kept_for_it()
    {
        await Ingest(Event(TimeoutEventType.Canceled, sent: Now.AddDays(-9), received: Now.AddDays(-9)));
        await ParkAt(Now.AddDays(-10));
        await Maintenance.RunRetention(Policy(Now) with { Parking = SixtyDays });
        var page = await Parked.Get(0, 10);

        var applied = await Parked.IngestParked([page[0].Seq], [Event(TimeoutEventType.Requested, sent: Now.AddDays(-10), received: Now.AddDays(-10))]);

        Assert.Multiple(async () =>
        {
            Assert.That(applied, Is.True);
            Assert.That((await Get()).Summary.State, Is.EqualTo(TimeoutState.Canceled), "the request is late");
            Assert.That(await Parked.Get(0, 10), Is.Empty, "the message left the table with its events");
        });

        await Maintenance.RunRetention(Policy(Now) with { Parking = SixtyDays });
        Assert.That(await Get(), Is.Null, "nothing parked holds the finished timeout back any more");
    }

    [Test]
    public async Task A_page_that_lost_a_message_to_the_parking_limits_is_not_applied()
    {
        var limits = new ParkingLimits(3000, TimeSpan.FromDays(30));
        for (var i = 0; i < 8; i++)
        {
            await Parked.Park(Park(new string((char)('a' + i), 1000)), limits, Now);
        }

        var page = await Parked.Get(0, 100);
        await Maintenance.RunRetention(Policy(Now) with { Parking = limits });

        var applied = await Parked.IngestParked([page[0].Seq, page[7].Seq], [Event(TimeoutEventType.Requested, timeoutId: "first"), Event(TimeoutEventType.Requested, timeoutId: "last")]);

        Assert.Multiple(async () =>
        {
            Assert.That(applied, Is.False);
            Assert.That(await Get("first"), Is.Null);
            Assert.That(await Get("last"), Is.Null, "the whole page is applied or none of it");
            Assert.That((await Parked.Get(0, 100)).Select(p => p.Seq), Does.Contain(page[7].Seq), "the page that is still parked stays parked");
        });
    }

    [Test]
    public async Task A_request_of_a_page_read_before_retention_dropped_it_does_not_resurrect_a_deleted_finished_timeout()
    {
        await Ingest(Event(TimeoutEventType.Canceled, sent: Now.AddDays(-9), received: Now.AddDays(-9)));
        await ParkAt(Now.AddDays(-31), Now.AddDays(-31));
        var page = await Parked.Get(0, 10);

        // The sweep drops the expired message and then, with nothing parked, deletes the finished timeout that the message would have met.
        await Maintenance.RunRetention(Policy(Now));
        Assert.That(await Get(), Is.Null, "the sweep deleted the finished timeout");

        var applied = await Parked.IngestParked([page[0].Seq], [Event(TimeoutEventType.Requested, sent: Now.AddDays(-31), received: Now.AddDays(-31))]);

        Assert.Multiple(async () =>
        {
            Assert.That(applied, Is.False);
            Assert.That(await Get(), Is.Null);
        });
    }

    [Test]
    public async Task Replay_pages_that_race_with_retention_never_leave_a_pending_timeout_behind()
    {
        const int timeouts = 20;

        for (var round = 0; round < 5; round++)
        {
            var ids = Enumerable.Range(0, timeouts).Select(i => $"r{round}-{i}").ToArray();
            foreach (var id in ids)
            {
                await Ingest(Event(TimeoutEventType.Canceled, timeoutId: id, sagaId: $"saga-{id}", sent: Now.AddDays(-9), received: Now.AddDays(-9)));
                await Parked.Park(Park(id, received: Now.AddDays(-10)), SixtyDays, Now.AddDays(-10));
            }

            // Three weeks later the parked messages are over the age limit. History keeps its partitions, so the race is about parked messages only.
            var later = Policy(Now.AddDays(21)) with { HistoryRetention = TimeSpan.FromDays(365) };
            var replayDone = false;

            var replay = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var page = await Parked.Get(0, 5);
                        if (page.Count == 0)
                        {
                            return;
                        }

                        var events = page
                            .Select(p => Encoding.UTF8.GetString(p.Body))
                            .Select(id => Event(TimeoutEventType.Requested, timeoutId: id, sagaId: $"saga-{id}", sent: Now.AddDays(-10), received: Now.AddDays(-10)))
                            .ToArray();
                        await Parked.IngestParked([.. page.Select(p => p.Seq)], events);
                    }
                }
                finally
                {
                    replayDone = true;
                }
            });

            var retention = Task.Run(async () =>
            {
                do
                {
                    await Maintenance.RunRetention(later);
                } while (!Volatile.Read(ref replayDone));
            });

            await Task.WhenAll(replay, retention);

            Assert.That((await Store.List(Query(TimeoutStatusFilter.Pending))).TotalCount, Is.EqualTo(0), $"round {round}");
        }
    }

    // ------------------------------------------------------------------ concurrency and volume

    [Test]
    public async Task Concurrent_writers_of_overlapping_batches_converge_without_losing_or_duplicating_anything()
    {
        const int timeouts = 40;

        // Every writer sends every event of every timeout, in its own order. The result has to be the same as for one writer.
        var events = Enumerable.Range(0, timeouts).SelectMany(i => new[]
        {
            Event(TimeoutEventType.Requested, timeoutId: $"c{i:00}", sagaId: $"s{i % 7}"),
            Event(TimeoutEventType.Rescheduled, timeoutId: $"c{i:00}", version: 2, sagaId: $"s{i % 7}", due: Now.AddHours(10), sent: Now.AddMinutes(1)),
            Event(TimeoutEventType.Rescheduled, timeoutId: $"c{i:00}", version: 3, sagaId: $"s{i % 7}", due: Now.AddHours(20), sent: Now.AddMinutes(2))
        }).ToArray();

        var writers = Enumerable.Range(0, 6).Select(w => Task.Run(async () =>
        {
            var random = new Random(w);
            for (var round = 0; round < 3; round++)
            {
                var shuffled = events.OrderBy(_ => random.Next()).ToArray();
                foreach (var chunk in shuffled.Chunk(25))
                {
                    await Store.Ingest(chunk);
                }
            }
        })).ToArray();

        await Task.WhenAll(writers);

        var page = await Store.List(Query(change: q => q with { PerPage = 100 }));
        Assert.Multiple(async () =>
        {
            Assert.That(page.TotalCount, Is.EqualTo(timeouts));
            Assert.That(page.Items.All(i => i.Version == 3 && i.DueUtc == Now.AddHours(20)), Is.True);
            foreach (var id in new[] { "c00", "c17", "c39" })
            {
                Assert.That((await Store.GetHistory(id)).Select(h => h.Version), Is.EqualTo(new long[] { 1, 2, 3 }), $"{id} has each event once");
            }
        });
    }

    [Test]
    public async Task Concurrent_completion_and_requests_of_one_saga_end_with_no_pending_timeout()
    {
        var writers = Enumerable.Range(0, 5).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
            {
                await Store.Ingest([
                    Event(TimeoutEventType.Requested, timeoutId: $"w{w}-{i}", sagaId: "shared"),
                    Event(TimeoutEventType.SagaCompleted, sagaId: "shared", sent: Now.AddMinutes(5))]);
            }
        }));

        await Task.WhenAll(writers);

        Assert.That((await Store.List(Query(TimeoutStatusFilter.Pending))).TotalCount, Is.EqualTo(0));
    }

    [Test]
    public async Task A_batch_of_thousands_of_events_is_applied()
    {
        var events = Enumerable.Range(0, 3000).Select(i => Event(TimeoutEventType.Requested, timeoutId: $"bulk{i:0000}", sagaId: $"s{i % 50}")).ToArray();

        var result = await Store.Ingest(events);

        Assert.Multiple(async () =>
        {
            Assert.That(result.Events, Is.EqualTo(3000));
            Assert.That(result.StateChanges, Is.EqualTo(3000));
            Assert.That(result.HistoryAppended, Is.EqualTo(3000));
            Assert.That((await Store.List(Query())).TotalCount, Is.EqualTo(3000));
        });
    }

    [Test]
    public async Task Text_with_unicode_and_quotes_is_stored_as_given()
    {
        const string name = "Salés'\"[x];--\U0001F600";

        await Ingest(Event(TimeoutEventType.Requested, endpoint: name, timeoutType: "Tü'pe"));

        var details = await Get();
        Assert.Multiple(() =>
        {
            Assert.That(details.Summary.EndpointName, Is.EqualTo(name));
            Assert.That(details.Summary.TimeoutType, Is.EqualTo("Tü'pe"));
        });
    }
}
