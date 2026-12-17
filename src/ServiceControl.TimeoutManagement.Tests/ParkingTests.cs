namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NServiceBus.CustomChecks;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.InMemory;
using ServiceControl.TimeoutManagement.Protocol;
using ServiceControl.TimeoutManagement.Retention;

[TestFixture]
class ParkingTests
{
    InMemoryTimeoutManagementStore store;
    FakeTimeProvider time;
    static readonly ParkingLimits Limits = new(1024 * 1024, TimeSpan.FromDays(30));

    [SetUp]
    public void SetUp()
    {
        store = new InMemoryTimeoutManagementStore();
        time = new FakeTimeProvider(TestData.Now);
    }

    static ParkedMessage Parked(string timeoutId, string protocol = "saga-timeouts/2.0", int size = 0, string endpoint = "Sales", DateTime? received = null, ParkReason reason = ParkReason.UnknownMajorVersion)
    {
        var body = TestData.RequestedBody(timeoutId) + new string(' ', size);
        return new ParkedMessage
        {
            ReceivedUtc = received ?? TestData.Now,
            Reason = reason,
            Protocol = protocol,
            MessageType = SagaTimeoutsProtocol.WireNames.TimeoutRequested,
            EndpointName = endpoint,
            HostId = "host-1",
            SentUtc = TestData.Now,
            ProtocolMajor = 2,
            Headers = TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested),
            Body = Encoding.UTF8.GetBytes(body)
        };
    }

    static async Task RunReplay(ParkedMessageReplayService replay)
    {
        await replay.StartAsync(CancellationToken.None);
        await replay.ExecuteTask;
    }

    [Test]
    public async Task Replay_does_not_hold_up_the_host_start()
    {
        var gate = new TaskCompletionSource();
        var parked = new BlockingParkedStore(store, gate.Task);
        var replay = new ParkedMessageReplayService(store, parked, store, time, NullLogger<ParkedMessageReplayService>.Instance);

        await replay.StartAsync(CancellationToken.None);

        Assert.That(replay.ExecuteTask.IsCompleted, Is.False, "StartAsync returned while the replay is still waiting on the store");

        gate.SetResult();
        await replay.ExecuteTask;
        await replay.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Replay_failure_is_logged_and_does_not_fault_the_service()
    {
        var parked = new BlockingParkedStore(store, Task.FromException(new InvalidOperationException("store is down")));
        var replay = new ParkedMessageReplayService(store, parked, store, time, NullLogger<ParkedMessageReplayService>.Instance);

        await replay.StartAsync(CancellationToken.None);

        Assert.That(async () => await replay.ExecuteTask, Throws.Nothing);
    }

    [Test]
    public async Task Replay_stops_quietly_when_the_host_stops()
    {
        var parked = new BlockingParkedStore(store, new TaskCompletionSource().Task);
        var replay = new ParkedMessageReplayService(store, parked, store, time, NullLogger<ParkedMessageReplayService>.Instance);

        await replay.StartAsync(CancellationToken.None);
        await replay.StopAsync(CancellationToken.None);

        // Stopping before the host got to run the replay leaves the task canceled. Either way it must not fault.
        Assert.That(replay.ExecuteTask.IsFaulted, Is.False);
    }

    sealed class BlockingParkedStore(IParkedMessageStore inner, Task gate) : IParkedMessageStore
    {
        public Task<int> Park(ParkedMessage message, ParkingLimits limits, DateTime nowUtc, CancellationToken cancellationToken = default) => inner.Park(message, limits, nowUtc, cancellationToken);

        public async Task<ParkedSummary> GetSummary(CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            return await inner.GetSummary(cancellationToken);
        }

        public Task<IReadOnlyList<ParkedMessage>> Get(long afterSeq, int take, CancellationToken cancellationToken = default) => inner.Get(afterSeq, take, cancellationToken);

        public Task Remove(IReadOnlyCollection<long> seqs, CancellationToken cancellationToken = default) => inner.Remove(seqs, cancellationToken);
    }

    [Test]
    public async Task Replay_applies_messages_this_version_understands_and_removes_them()
    {
        // A message an earlier ServiceControl parked, which this one understands: the headers say 1.0.
        await store.Park(Parked("t1"), Limits, TestData.Now);
        var replay = new ParkedMessageReplayService(store, store, store, time, NullLogger<ParkedMessageReplayService>.Instance);

        await RunReplay(replay);

        Assert.Multiple(async () =>
        {
            Assert.That((await store.GetSummary()).Count, Is.EqualTo(0));
            Assert.That(await store.Get("t1", TimeSpan.Zero, TestData.Now), Is.Not.Null);
        });
    }

    [Test]
    public async Task Replay_keeps_messages_that_still_need_a_later_version()
    {
        var future = Parked("t1") with { Headers = TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested, "saga-timeouts/2.0") };
        await store.Park(future, Limits, TestData.Now);
        var replay = new ParkedMessageReplayService(store, store, store, time, NullLogger<ParkedMessageReplayService>.Instance);

        await RunReplay(replay);

        Assert.Multiple(async () =>
        {
            Assert.That((await store.GetSummary()).Count, Is.EqualTo(1));
            Assert.That(await store.Get("t1", TimeSpan.Zero, TestData.Now), Is.Null);
        });
    }

    [Test]
    public async Task Replay_applies_messages_in_the_order_they_were_received()
    {
        await store.Park(Parked("t1") with { Body = Encoding.UTF8.GetBytes(TestData.RequestedBody("t1", 2)) }, Limits, TestData.Now);
        await store.Park(Parked("t1"), Limits, TestData.Now);
        var replay = new ParkedMessageReplayService(store, store, store, time, NullLogger<ParkedMessageReplayService>.Instance);

        await RunReplay(replay);

        // Version 2 arrived first, so a replay that did not order by version would let version 1 overwrite it.
        Assert.That((await store.Get("t1", TimeSpan.Zero, TestData.Now))!.Summary.Version, Is.EqualTo(2));
    }

    [Test]
    public async Task Replay_skips_when_another_host_holds_the_lease()
    {
        await store.Park(Parked("t1"), Limits, TestData.Now);
        await store.TryAcquireLease(ParkedMessageReplayService.LeaseName, "other-host", TimeSpan.FromMinutes(5), TestData.Now);
        var replay = new ParkedMessageReplayService(store, store, store, time, NullLogger<ParkedMessageReplayService>.Instance);

        await RunReplay(replay);

        Assert.That((await store.GetSummary()).Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Retention_bounds_parking_by_size_and_reports_what_it_dropped()
    {
        var limits = new ParkingLimits(4000, TimeSpan.FromDays(30));
        var droppedWhileParking = 0;

        for (var i = 0; i < 10; i++)
        {
            droppedWhileParking += await store.Park(Parked($"t{i}", size: 1000), limits, TestData.Now);
        }

        var parkedBeforeRetention = (await store.GetSummary()).Count;
        var retention = await store.RunRetention(PolicyWith(limits));

        var summary = await store.GetSummary();
        Assert.Multiple(() =>
        {
            Assert.That(droppedWhileParking, Is.Zero);
            Assert.That(parkedBeforeRetention, Is.EqualTo(10));
            Assert.That(summary.Bytes, Is.LessThanOrEqualTo(4000));
            Assert.That(retention.ParkedDropped, Is.GreaterThan(0));
            Assert.That(summary.DroppedTotal, Is.EqualTo(retention.ParkedDropped));
            Assert.That(summary.Count + retention.ParkedDropped, Is.EqualTo(10));
        });
    }

    static RetentionPolicy PolicyWith(ParkingLimits limits) => new()
    {
        NowUtc = TestData.Now,
        HistoryRetention = TimeSpan.FromDays(14),
        TerminalRetention = TimeSpan.FromDays(7),
        TombstoneRetention = TimeSpan.FromDays(30),
        OperationRetention = TimeSpan.FromDays(14),
        InstanceRetention = TimeSpan.FromDays(30),
        Parking = limits
    };

    [Test]
    public async Task Parking_is_bounded_by_age()
    {
        var limits = new ParkingLimits(1024 * 1024, TimeSpan.FromDays(1));
        await store.Park(Parked("old", received: TestData.Now.AddDays(-3)), limits, TestData.Now.AddDays(-3));

        var dropped = await store.Park(Parked("new"), limits, TestData.Now);

        Assert.Multiple(async () =>
        {
            Assert.That(dropped, Is.EqualTo(1));
            Assert.That((await store.GetSummary()).Count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task The_custom_check_passes_without_parked_messages_and_names_the_senders_when_it_fails()
    {
        var check = new ParkedMessagesCustomCheck(store);
        Assert.That((await check.PerformCheck()).HasFailed, Is.False);

        await store.Park(Parked("t1", "saga-timeouts/2.1", endpoint: "Sales"), Limits, TestData.Now);
        await store.Park(Parked("t2", "saga-timeouts/2.1", endpoint: "Sales"), Limits, TestData.Now);
        await store.Park(Parked("t3", "saga-timeouts/1.4", endpoint: "Billing", reason: ParkReason.UnknownMessageType), Limits, TestData.Now);

        var result = await check.PerformCheck();

        Assert.Multiple(() =>
        {
            Assert.That(result.HasFailed, Is.True);
            Assert.That(result.FailureReason, Does.Contain("Sales (saga-timeouts/2.1, 2 messages)"));
            Assert.That(result.FailureReason, Does.Contain("Billing (saga-timeouts/1.4, 1 messages)"));
            Assert.That(result.FailureReason, Does.Contain("saga-timeouts/1.0"));
        });
    }

    [Test]
    public async Task Parked_messages_track_the_protocol_of_the_sending_instance()
    {
        await store.Park(Parked("t1") with { ProtocolMajor = 2, ProtocolMinor = 0 }, Limits, TestData.Now);

        var protocol = await store.GetEndpointProtocol("Sales");

        Assert.That(protocol, Is.EqualTo(new EndpointProtocolInfo("Sales", 2, 0, 1)));
    }

    [Test]
    public async Task Retention_skips_the_sweep_while_another_host_holds_the_lease()
    {
        var settings = new TimeoutManagementSettings { Queue = "q", HistoryRetention = TimeSpan.FromDays(1) };
        await store.Ingest([TestData.Event(TimeoutEventType.Requested, received: TestData.Now.AddDays(-5), sent: TestData.Now.AddDays(-5))]);
        await store.TryAcquireLease(TimeoutRetentionService.LeaseName, "other-host", TimeSpan.FromMinutes(5), TestData.Now);
        var service = new TimeoutRetentionService(store, settings, time, NullLogger<TimeoutRetentionService>.Instance);

        await service.Sweep();
        Assert.That((await store.GetHistory("t1"))!.Count, Is.EqualTo(1), "the other host owns the sweep");

        await store.ReleaseLease(TimeoutRetentionService.LeaseName, "other-host");
        await service.Sweep();
        Assert.That((await store.GetHistory("t1"))!.Count, Is.EqualTo(0));
    }
}
