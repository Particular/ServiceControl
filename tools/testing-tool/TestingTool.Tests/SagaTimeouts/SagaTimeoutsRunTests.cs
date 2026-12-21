using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NServiceBus;
using NUnit.Framework;
using TestingTool.SagaTimeouts;
using TestingTool.Tests.Smoke;

namespace TestingTool.Tests.SagaTimeouts;

public class SagaTimeoutsRunTests
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    FakeMessageSession session = null!;
    FakeTimeProvider time = null!;
    Queue<QuickTimeoutAction> choices = null!;

    [SetUp]
    public void SetUp()
    {
        session = new FakeMessageSession();
        time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        choices = new Queue<QuickTimeoutAction>();
    }

    SagaTimeoutsRun CreateRun(string runId) =>
        new(session, runId, () => choices.Count > 0 ? choices.Dequeue() : QuickTimeoutAction.LeaveAlone, NullLogger.Instance);

    static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "Timed out waiting for the run");
            await Task.Delay(5);
        }
    }

    async Task AdvanceAndWait(TimeSpan by, int expectedStarts)
    {
        time.Advance(by);
        await WaitFor(() => Starts().Count == expectedStarts);
    }

    List<StartManagedTimeoutSaga> Starts() => [.. session.Sent.Select(s => s.Message).OfType<StartManagedTimeoutSaga>()];

    [Test]
    public async Task Starts_one_saga_immediately_and_then_one_per_interval()
    {
        using var cts = new CancellationTokenSource();
        var run = CreateRun("run-a");
        var loop = run.RunAsync(Interval, time, cts.Token);

        await WaitFor(() => Starts().Count == 1);
        await Task.Delay(50);
        time.Advance(Interval - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        Assert.That(Starts(), Has.Count.EqualTo(1), "No start before the interval has passed");

        await AdvanceAndWait(TimeSpan.FromSeconds(1), 2);
        await AdvanceAndWait(Interval, 3);

        cts.Cancel();
        await loop;
        Assert.That(Starts().Select(s => s.Sequence), Is.EqualTo([1L, 2L, 3L]));
    }

    [Test]
    public async Task Makes_the_first_and_every_third_saga_Manual_and_the_rest_Quick()
    {
        var run = CreateRun("run-a");

        for (var i = 0; i < 7; i++)
        {
            await run.TickAsync(CancellationToken.None);
        }

        Assert.That(Starts().Select(s => s.Role), Is.EqualTo([
            ManagedTimeoutRole.Manual, ManagedTimeoutRole.Quick, ManagedTimeoutRole.Quick,
            ManagedTimeoutRole.Manual, ManagedTimeoutRole.Quick, ManagedTimeoutRole.Quick,
            ManagedTimeoutRole.Manual]));
        Assert.That(Starts().Where(s => s.Role == ManagedTimeoutRole.Manual).Select(s => s.Lifetime), Is.All.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(Starts().Where(s => s.Role == ManagedTimeoutRole.Quick).Select(s => s.Lifetime), Is.All.EqualTo(TimeSpan.FromSeconds(90)));
        Assert.That(Starts().Select(s => s.InstanceKey), Is.EqualTo(["run-a-1", "run-a-2", "run-a-3", "run-a-4", "run-a-5", "run-a-6", "run-a-7"]));
    }

    [Test]
    public async Task Mutates_a_Quick_saga_on_the_next_tick_according_to_the_chosen_action()
    {
        choices.Enqueue(QuickTimeoutAction.Reschedule);
        choices.Enqueue(QuickTimeoutAction.Cancel);
        choices.Enqueue(QuickTimeoutAction.LeaveAlone);
        var run = CreateRun("run-a");

        for (var i = 0; i < 5; i++)
        {
            await run.TickAsync(CancellationToken.None);
        }

        var sent = session.Sent.Select(s => s.Message).ToList();
        Assert.That(sent.Select(m => m.GetType()), Is.EqualTo([
            typeof(StartManagedTimeoutSaga), // 1 Manual
            typeof(StartManagedTimeoutSaga), // 2 Quick
            typeof(RescheduleManagedTimeout), // 2 rescheduled on tick 3
            typeof(StartManagedTimeoutSaga), // 3 Quick
            typeof(CancelManagedTimeout), // 3 canceled on tick 4
            typeof(StartManagedTimeoutSaga), // 4 Manual
            typeof(StartManagedTimeoutSaga) // 5 Quick, 4 is Manual so nothing to mutate
        ]));
        var reschedule = (RescheduleManagedTimeout)sent[2];
        Assert.That(reschedule.InstanceKey, Is.EqualTo("run-a-2"));
        Assert.That(reschedule.Delay, Is.EqualTo(TimeSpan.FromMinutes(2)));
        Assert.That(((CancelManagedTimeout)sent[4]).InstanceKey, Is.EqualTo("run-a-3"));
    }

    [Test]
    public async Task Never_mutates_a_Manual_saga()
    {
        // Every choice asks for a mutation, so only the rule about Manual sagas can keep them out.
        for (var i = 0; i < 30; i++)
        {
            choices.Enqueue(i % 2 == 0 ? QuickTimeoutAction.Reschedule : QuickTimeoutAction.Cancel);
        }

        var run = CreateRun("run-a");
        for (var i = 0; i < 30; i++)
        {
            await run.TickAsync(CancellationToken.None);
        }

        var manual = Starts().Where(s => s.Role == ManagedTimeoutRole.Manual).Select(s => s.InstanceKey).ToHashSet();
        var mutated = session.Sent.Select(s => s.Message).Select(m => m switch
        {
            RescheduleManagedTimeout r => r.InstanceKey,
            CancelManagedTimeout c => c.InstanceKey,
            _ => null
        }).OfType<string>().ToList();

        Assert.That(manual, Is.Not.Empty);
        Assert.That(mutated, Is.Not.Empty);
        Assert.That(mutated, Is.All.Not.AnyOf(manual));
        Assert.That(mutated.Distinct().Count(), Is.EqualTo(mutated.Count), "At most one automatic decision per saga");
    }

    [Test]
    public async Task A_stall_does_not_catch_up_with_a_burst()
    {
        choices.Enqueue(QuickTimeoutAction.Reschedule);
        using var cts = new CancellationTokenSource();
        var run = CreateRun("run-a");
        var loop = run.RunAsync(Interval, time, cts.Token);

        await WaitFor(() => Starts().Count == 1);
        await AdvanceAndWait(Interval, 2);
        var before = session.Sent.Count;

        // Ten missed intervals.
        time.Advance(Interval * 10);
        await WaitFor(() => session.Sent.Count > before);
        await Task.Delay(100);

        cts.Cancel();
        await loop;
        var after = session.Sent.Skip(before).Select(s => s.Message).ToList();
        Assert.That(after.OfType<StartManagedTimeoutSaga>().Count(), Is.EqualTo(1), "One start for the whole stall");
        Assert.That(after.Count(m => m is RescheduleManagedTimeout or CancelManagedTimeout), Is.LessThanOrEqualTo(1));
    }

    [Test]
    public async Task Stop_ends_the_sends_and_a_new_run_never_mutates_a_saga_of_the_previous_run()
    {
        choices.Enqueue(QuickTimeoutAction.Cancel);
        choices.Enqueue(QuickTimeoutAction.Cancel);

        // Run one starts a Manual saga and a Quick saga, then stops before the tick that would mutate the Quick one.
        using var firstRun = new CancellationTokenSource();
        var first = CreateRun("run-1");
        var firstLoop = first.RunAsync(Interval, time, firstRun.Token);
        await WaitFor(() => Starts().Count == 1);
        await AdvanceAndWait(Interval, 2);
        firstRun.Cancel();
        await firstLoop;

        var sentAtStop = session.Sent.Count;
        time.Advance(Interval * 3);
        await Task.Delay(100);
        Assert.That(session.Sent, Has.Count.EqualTo(sentAtStop), "Nothing is sent after Stop");

        // Run two is a new object with a new run ID and no memory of run one.
        using var secondRun = new CancellationTokenSource();
        var second = CreateRun("run-2");
        var secondLoop = second.RunAsync(Interval, time, secondRun.Token);
        await WaitFor(() => Starts().Count == 3);
        await AdvanceAndWait(Interval, 4);
        await AdvanceAndWait(Interval, 5);
        secondRun.Cancel();
        await secondLoop;

        var mutationKeys = session.Sent.Select(s => s.Message).Select(m => m switch
        {
            RescheduleManagedTimeout r => r.InstanceKey,
            CancelManagedTimeout c => c.InstanceKey,
            _ => null
        }).OfType<string>().ToList();
        Assert.That(mutationKeys, Is.EqualTo(["run-2-2"]));
        Assert.That(Starts().Select(s => s.InstanceKey), Is.EqualTo(["run-1-1", "run-1-2", "run-2-1", "run-2-2", "run-2-3"]));
    }

    [Test]
    public async Task Counts_failed_sends_and_keeps_going()
    {
        var failures = 0;
        var successes = 0;
        var failing = new ThrowingSession();
        var run = new SagaTimeoutsRun(failing, "run-a", () => QuickTimeoutAction.Cancel, NullLogger.Instance, () => successes++, () => failures++);

        await run.TickAsync(CancellationToken.None);
        failing.Fail = false;
        await run.TickAsync(CancellationToken.None);

        Assert.That(failures, Is.EqualTo(1));
        Assert.That(successes, Is.EqualTo(1));
        Assert.That(failing.Sent.Select(s => s.Message).OfType<StartManagedTimeoutSaga>().Single().Sequence, Is.EqualTo(2));
    }

    sealed class ThrowingSession : IMessageSession
    {
        public bool Fail { get; set; } = true;
        public List<(object Message, SendOptions Options)> Sent { get; } = [];

        public Task Send(object message, SendOptions sendOptions, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("The transport is down");
            }

            Sent.Add((message, sendOptions));
            return Task.CompletedTask;
        }

        public Task Send<T>(Action<T> messageConstructor, SendOptions sendOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object message, PublishOptions publishOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish<T>(Action<T> messageConstructor, PublishOptions publishOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Subscribe(Type eventType, SubscribeOptions subscribeOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Unsubscribe(Type eventType, UnsubscribeOptions unsubscribeOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
