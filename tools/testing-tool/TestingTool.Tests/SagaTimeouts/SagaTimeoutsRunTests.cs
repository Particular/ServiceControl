using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using TestingTool.SagaTimeouts;
using TestingTool.Tests.Smoke;

namespace TestingTool.Tests.SagaTimeouts;

public class SagaTimeoutsRunTests
{
    [Test]
    public async Task Starts_immediately_and_waits_for_the_next_interval()
    {
        var interval = TimeSpan.FromSeconds(15);
        var session = new FakeMessageSession();
        var clock = new FakeTimeProvider();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = new SagaTimeoutsRun(session, "run-a", () => QuickTimeoutAction.LeaveAlone, NullLogger.Instance);
        var loop = run.RunAsync(interval, clock, stop.Token);

        Assert.That(session.Sent, Has.Count.EqualTo(1));
        clock.Advance(interval - TimeSpan.FromSeconds(1));
        Assert.That(session.Sent, Has.Count.EqualTo(1));

        clock.Advance(TimeSpan.FromSeconds(1));
        while (session.Sent.Count < 2)
        {
            await Task.Delay(10, stop.Token);
        }

        stop.Cancel();
        await loop;
        Assert.That(session.Sent.Select(s => s.Message).OfType<StartManagedTimeoutSaga>().Select(s => s.Sequence), Is.EqualTo(new[] { 1L, 2L }));
    }

    [Test]
    public async Task Mutates_only_quick_timeouts_and_leaves_some_to_fire()
    {
        var session = new FakeMessageSession();
        var choices = new Queue<QuickTimeoutAction>([QuickTimeoutAction.Reschedule, QuickTimeoutAction.Cancel, QuickTimeoutAction.LeaveAlone]);
        var run = new SagaTimeoutsRun(session, "run-a", choices.Dequeue, NullLogger.Instance);

        for (var i = 0; i < 6; i++)
        {
            await run.TickAsync(CancellationToken.None);
        }

        var messages = session.Sent.Select(s => s.Message).ToArray();
        var starts = messages.OfType<StartManagedTimeoutSaga>().ToArray();
        Assert.That(starts.Select(s => (s.Role, s.Lifetime)), Is.EqualTo(new[]
        {
            (ManagedTimeoutRole.Manual, TimeSpan.FromMinutes(5)),
            (ManagedTimeoutRole.Quick, TimeSpan.FromSeconds(90)),
            (ManagedTimeoutRole.Quick, TimeSpan.FromSeconds(90)),
            (ManagedTimeoutRole.Manual, TimeSpan.FromMinutes(5)),
            (ManagedTimeoutRole.Quick, TimeSpan.FromSeconds(90)),
            (ManagedTimeoutRole.Quick, TimeSpan.FromSeconds(90))
        }));
        Assert.That(messages, Has.Length.EqualTo(8));
        Assert.That(messages[2], Is.TypeOf<RescheduleManagedTimeout>());
        Assert.That(((RescheduleManagedTimeout)messages[2]).InstanceKey, Is.EqualTo(starts[1].InstanceKey));
        Assert.That(messages[4], Is.TypeOf<CancelManagedTimeout>());
        Assert.That(((CancelManagedTimeout)messages[4]).InstanceKey, Is.EqualTo(starts[2].InstanceKey));
    }
}
