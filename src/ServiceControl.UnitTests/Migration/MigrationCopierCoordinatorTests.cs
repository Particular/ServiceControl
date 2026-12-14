#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.Migration;

[TestFixture]
class MigrationCopierCoordinatorTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Test]
    public void A_new_coordinator_is_idle_with_no_run_behind_it()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());

        Assert.That(coordinator.Snapshot, Is.EqualTo(new MigrationCopierSnapshot(MigrationCopierRunState.Idle, null, null, null, null)));
    }

    [Test]
    public async Task A_wait_ends_when_a_resume_is_signalled()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        var waiting = coordinator.WaitForResume(CancellationToken.None);

        Assert.That(waiting.IsCompleted, Is.False, "nothing has been signalled yet");

        coordinator.SignalResume();

        await waiting.WaitAsync(Patience);
    }

    [Test]
    public async Task A_resume_wakes_one_wait_only()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        coordinator.SignalResume();
        await coordinator.WaitForResume(CancellationToken.None).WaitAsync(Patience);

        var second = coordinator.WaitForResume(CancellationToken.None);

        Assert.That(second.IsCompleted, Is.False, "a resume already acted on would otherwise start run after run without waiting");

        coordinator.SignalResume();

        await second.WaitAsync(Patience);
    }

    [Test]
    public async Task A_resume_signalled_before_a_run_began_is_consumed_by_that_run()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        coordinator.SignalResume();
        coordinator.BeginRun(CancellationToken.None);
        coordinator.EngineStopped();
        coordinator.EndRun(MigrationCopierRunState.Idle);

        var waiting = coordinator.WaitForResume(CancellationToken.None);

        Assert.That(waiting.IsCompleted, Is.False, "the run that began after the resume already read the rows it changed");

        coordinator.SignalResume();

        await waiting.WaitAsync(Patience);
    }

    [Test]
    public async Task A_resume_signalled_during_a_run_wakes_the_wait_after_it()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        coordinator.BeginRun(CancellationToken.None);
        coordinator.SignalResume();
        coordinator.EngineStopped();
        coordinator.EndRun(MigrationCopierRunState.Idle);

        await coordinator.WaitForResume(CancellationToken.None).WaitAsync(Patience);
    }

    [Test]
    public void A_wait_ends_when_the_host_stops()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        using var host = new CancellationTokenSource();
        var waiting = coordinator.WaitForResume(host.Token);

        host.Cancel();

        Assert.That(async () => await waiting.WaitAsync(Patience), Throws.InstanceOf<OperationCanceledException>(), "a shutdown must not wait for a resume that never comes");
    }

    [Test]
    public void Beginning_a_run_reports_running_and_clears_the_last_stop()
    {
        var clock = new FakeTimeProvider();
        using var coordinator = new MigrationCopierCoordinator(clock);
        coordinator.EndRun(MigrationCopierRunState.Stopped, "The RavenDB migration source could not be opened");
        var stoppedAt = clock.GetUtcNow().UtcDateTime;

        Assert.That(coordinator.Snapshot, Is.EqualTo(new MigrationCopierSnapshot(MigrationCopierRunState.Stopped, null, null, stoppedAt, "The RavenDB migration source could not be opened")));

        clock.Advance(TimeSpan.FromMinutes(1));
        var token = coordinator.BeginRun(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(coordinator.Snapshot, Is.EqualTo(new MigrationCopierSnapshot(MigrationCopierRunState.Running, null, clock.GetUtcNow().UtcDateTime, null, null)),
                "an old error shown beside a running copy would read as a current one");
            Assert.That(token.IsCancellationRequested, Is.False);
        }
    }

    [Test]
    public void Reporting_a_category_names_it_until_the_run_ends()
    {
        var clock = new FakeTimeProvider();
        using var coordinator = new MigrationCopierCoordinator(clock);
        coordinator.BeginRun(CancellationToken.None);
        var runStartedAt = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromSeconds(3));

        coordinator.Report("EventLog", 1200);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(coordinator.Snapshot.CurrentCategoryId, Is.EqualTo("EventLog"));
            Assert.That(coordinator.Snapshot.CategoryStartedAt, Is.EqualTo(clock.GetUtcNow().UtcDateTime), "the rate is measured from when the run started on the category");
            Assert.That(coordinator.Snapshot.ProcessedAtCategoryStart, Is.EqualTo(1200), "rows accounted for by earlier runs are not this run's rate");
        }

        coordinator.EngineStopped();
        coordinator.EndRun(MigrationCopierRunState.Idle);

        Assert.That(coordinator.Snapshot, Is.EqualTo(new MigrationCopierSnapshot(MigrationCopierRunState.Idle, null, runStartedAt, clock.GetUtcNow().UtcDateTime, null)));
    }

    [Test]
    public void The_run_token_follows_the_host_token()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        using var host = new CancellationTokenSource();
        var token = coordinator.BeginRun(host.Token);

        host.Cancel();

        Assert.That(token.IsCancellationRequested, Is.True);
    }

    [Test]
    public void A_second_run_cannot_begin_while_one_is_active()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        coordinator.BeginRun(CancellationToken.None);

        Assert.That(() => coordinator.BeginRun(CancellationToken.None), Throws.InvalidOperationException, "two runs would be two writers of the same checkpoint rows");
    }

    [Test]
    public void A_run_ends_idle_or_stopped_only()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        coordinator.BeginRun(CancellationToken.None);

        Assert.That(() => coordinator.EndRun(MigrationCopierRunState.Running), Throws.InstanceOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public async Task Stopping_with_no_run_active_answers_true_at_once()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await coordinator.StopRun(TimeSpan.Zero), Is.True);
            Assert.That(coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Idle), "there was nothing to put into Stopping");
        }
    }

    [Test]
    public async Task Stopping_a_run_cancels_its_token_and_reports_stopping_until_the_engine_has_stopped()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        var token = coordinator.BeginRun(CancellationToken.None);

        var stopped = await coordinator.StopRun(TimeSpan.Zero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.False, "the engine has not said it stopped");
            Assert.That(token.IsCancellationRequested, Is.True);
            Assert.That(coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Stopping));
        }

        coordinator.EngineStopped();

        Assert.That(await coordinator.StopRun(TimeSpan.Zero), Is.True, "the engine stopped, so there is nothing left to wait for");

        coordinator.EndRun(MigrationCopierRunState.Idle);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Idle));
            Assert.That(coordinator.Snapshot.StoppedAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task Stopping_waits_for_the_engine_to_stop()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        coordinator.BeginRun(CancellationToken.None);

        var stopping = coordinator.StopRun(TimeSpan.FromMinutes(1));

        Assert.That(stopping.IsCompleted, Is.False);

        coordinator.EngineStopped();

        Assert.That(await stopping.WaitAsync(Patience), Is.True);
    }

    [Test]
    public async Task Stopping_gives_up_once_the_wait_has_passed()
    {
        var clock = new FakeTimeProvider();
        using var coordinator = new MigrationCopierCoordinator(clock);
        coordinator.BeginRun(CancellationToken.None);
        var stopping = coordinator.StopRun(TimeSpan.FromMinutes(1));

        clock.Advance(TimeSpan.FromMinutes(1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await stopping.WaitAsync(Patience), Is.False, "the engine never said it stopped");
            Assert.That(coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Stopping), "the run is still being stopped, and only EndRun says otherwise");
        }
    }

    [Test]
    public void Stopping_propagates_the_callers_cancellation()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        coordinator.BeginRun(CancellationToken.None);
        using var caller = new CancellationTokenSource();
        var stopping = coordinator.StopRun(TimeSpan.FromMinutes(1), caller.Token);

        caller.Cancel();

        Assert.That(async () => await stopping.WaitAsync(Patience), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Disposing_cancels_the_run_and_releases_a_stop_waiting_on_it()
    {
        var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        var token = coordinator.BeginRun(CancellationToken.None);
        var stopping = coordinator.StopRun(TimeSpan.FromMinutes(1));

        coordinator.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(token.IsCancellationRequested, Is.True);
            Assert.That(await stopping.WaitAsync(Patience), Is.True);
        }
    }

    [Test]
    public async Task A_hold_released_twice_admits_one_waiter_only()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        var first = await coordinator.Exclusive();
        var second = coordinator.Exclusive();
        var third = coordinator.Exclusive();

        first.Dispose();
        first.Dispose();

        using var held = await second.WaitAsync(Patience);

        Assert.That(third.IsCompleted, Is.False, "the copier releases its hold early and its using block releases it again");
    }

    [Test]
    public async Task A_wait_for_the_rows_ends_when_its_token_is_cancelled()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        using var held = await coordinator.Exclusive();
        using var caller = new CancellationTokenSource();
        var waiting = coordinator.Exclusive(caller.Token);

        caller.Cancel();

        Assert.That(async () => await waiting.WaitAsync(Patience), Throws.InstanceOf<OperationCanceledException>(), "a client that disconnects must not keep its place in the queue");
    }

    [Test]
    public async Task A_holder_of_the_rows_can_stop_a_run_and_see_it_stop()
    {
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        var token = coordinator.BeginRun(CancellationToken.None);
        using var held = await coordinator.Exclusive();

        var stopping = coordinator.StopRun(TimeSpan.FromMinutes(1));

        Assert.That(token.IsCancellationRequested, Is.True);

        coordinator.EngineStopped();

        Assert.That(await stopping.WaitAsync(Patience), Is.True, "the copier signals its engine stopped without the rows, so a date change holding them can wait for it");
    }
}
