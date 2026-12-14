#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Infrastructure.DomainEvents;
using ServiceControl.Migration;
using ServiceControl.Migration.Checks;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;
using ServiceControl.UnitTests.Operations;
using Contracts = ServiceControl.Api.Contracts;

[TestFixture]
[NonParallelizable]
class OptionalCategoryCopyRunTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    static readonly DateTimeOffset Start = new(2026, 11, 19, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_finished_copy_is_over_and_clears_a_stale_cancel_marker_without_a_source()
    {
        using var harness = new Harness();
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete));
        harness.Readiness.CancelRequestedMarker = harness.Now;

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Finished));
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.Null, "a cancel marker left behind would show a finished copy with a cancel pending for good");
            Assert.That(harness.DomainEvents.RaisedEvents, Is.Empty, "nothing was abandoned, so no cancel is announced");
            Assert.That(harness.SourceFactory.Created, Is.Zero);
        }
    }

    [Test]
    public async Task A_run_starts_every_optional_category_nobody_started_as_a_start_with_no_date_would()
    {
        using var harness = new Harness();
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        harness.Readiness.HostOpenedMarker = harness.Now.AddSeconds(-5);
        var settings = NewSettings();

        var outcome = await harness.Run();

        var started = harness.DomainEvents.RaisedEvents.OfType<MigrationCategoryStarted>().ToArray();
        var eventLog = await harness.Store.Read(MigrationCategoryIds.EventLog);
        var archived = await harness.Store.Read(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        var latest = MigrationCopiesFromRules.Latest(harness.Readiness.HostOpenedMarker);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Finished));
            Assert.That(started.Select(@event => @event.CategoryId), Is.EqualTo(new[] { MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments, MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages }), "registry order");
            Assert.That(started.Select(@event => @event.StartedAt), Is.All.EqualTo(harness.Now));
            Assert.That(MigrationCheckpointRules.CopiesFromOf(eventLog!), Is.EqualTo(MigrationCopiesFromRules.Earliest(settings.EventsRetentionPeriod, harness.Now, latest)), "a windowed category copies from the earliest date, as a start with no date does");
            Assert.That(MigrationCheckpointRules.CopiesFromOf(archived!), Is.EqualTo(MigrationCopiesFromRules.Earliest(settings.ErrorRetentionPeriod, harness.Now, latest)));
            Assert.That(started.Single(@event => @event.CategoryId == MigrationCategoryIds.EventLog).CopiesFrom, Is.EqualTo(MigrationCheckpointRules.CopiesFromOf(eventLog!)));
            Assert.That(started.Where(@event => @event.CategoryId is MigrationCategoryIds.UnresolvedFailedMessages or MigrationCategoryIds.GroupComments).Select(@event => @event.CopiesFrom), Is.All.Null, "a category without a window takes no date");
            Assert.That((await harness.Store.ReadAll()).Where(row => MigrationCategoryRegistry.KindOf(row.CategoryId) == MigrationCategoryKind.Optional).Select(row => row.State), Is.All.EqualTo(MigrationCategoryState.Complete));
        }
    }

    [Test]
    public async Task A_run_writes_the_source_total_of_the_categories_it_started()
    {
        using var harness = new Harness();
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        foreach (var index in Enumerable.Range(1, 3))
        {
            harness.Source.SetBody($"FailedMessages/{index}", new MigrationBody(new byte[] { 1 }, "text/plain"));
        }

        harness.Source.Seed(MigrationCategoryIds.UnresolvedFailedMessages, [.. Enumerable.Range(1, 3).Select(index => new MigrationRow($"FailedMessages/{index}", new object(), new Dictionary<string, object?>()))]);
        harness.Source.Seed(MigrationCategoryIds.GroupComments, [.. Enumerable.Range(1, 2).Select(index => new MigrationRow($"GroupComment/{index}", new object(), new Dictionary<string, object?>()))]);

        await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await harness.Store.Read(MigrationCategoryIds.UnresolvedFailedMessages))!.SourceTotal, Is.EqualTo(3));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.GroupComments))!.SourceTotal, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task A_run_stores_the_source_total_of_every_planned_category_before_it_copies_any()
    {
        var inner = new InMemoryMigrationSource();
        var source = new RefusingSource(inner, new InvalidOperationException("The RavenDB index EventLogItems/ByRaisedAt is missing"));
        source.FinishDisposing();
        using var harness = new Harness(source: source);
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        inner.Seed(MigrationCategoryIds.GroupComments, [.. Enumerable.Range(1, 2).Select(index => new MigrationRow($"GroupComment/{index}", new object(), new Dictionary<string, object?>()))]);

        var outcome = await harness.Run();
        var row = await harness.Store.Read(MigrationCategoryIds.GroupComments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Stopped));
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.NotStarted));
            Assert.That(row.SourceTotal, Is.EqualTo(2));
            Assert.That(inner.EstimateCalls.Select(call => call.CategoryId), Is.EqualTo(new[] { MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments, MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages }));
            Assert.That(inner.EstimateCalls.Single(call => call.CategoryId == MigrationCategoryIds.EventLog).CopiesFrom, Is.EqualTo(MigrationCheckpointRules.CopiesFromOf((await harness.Store.Read(MigrationCategoryIds.EventLog))!)));
        }
    }

    [Test]
    public async Task A_category_whose_estimate_fails_has_no_total_before_it_copies()
    {
        var inner = new InMemoryMigrationSource { EstimateFailure = new InvalidOperationException("The index is stale") };
        var source = new RefusingSource(inner, new InvalidOperationException("The RavenDB index EventLogItems/ByRaisedAt is missing"));
        source.FinishDisposing();
        using var harness = new Harness(source: source);
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        inner.Seed(MigrationCategoryIds.GroupComments, [new MigrationRow("GroupComment/1", new object(), new Dictionary<string, object?>())]);

        _ = await harness.Run();
        var row = await harness.Store.Read(MigrationCategoryIds.GroupComments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.NotStarted));
            Assert.That(row.SourceTotal, Is.Null);
        }
    }

    [Test]
    public async Task A_total_that_fails_to_save_leaves_the_run_copying()
    {
        var store = new FailingTotalStore(new InMemoryMigrationCheckpointStore(), MigrationCategoryIds.EventLog);
        using var harness = new Harness(store);
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        var ids = await harness.SeedEventLog(2);

        var outcome = await harness.Run();
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Failures, Is.EqualTo(1));
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Finished));
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(row.LastError, Is.Null);
            Assert.That(harness.Target.RowsHandedToWrite(MigrationCategoryIds.EventLog).Select(written => written.SourceId), Is.EquivalentTo(ids));
        }
    }

    [Test]
    public async Task A_run_leaves_a_category_this_build_cannot_copy_unstarted_and_the_run_waiting()
    {
        using var harness = new Harness();
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        harness.Source.Unsupported.Add(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Waiting), "ServicePulse can still abandon the category, so the loop waits for its wake");
            Assert.That(await harness.Store.Read(MigrationCategoryIds.ArchivedAndResolvedFailedMessages), Is.Null);
            Assert.That(harness.DomainEvents.RaisedEvents.OfType<MigrationCategoryStarted>().Select(@event => @event.CategoryId), Does.Not.Contain(MigrationCategoryIds.ArchivedAndResolvedFailedMessages));
        }
    }

    [Test]
    public async Task A_second_run_starts_nothing_again_and_an_abandoned_category_stays_abandoned()
    {
        using var harness = new Harness();
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        await harness.Store.Upsert(MigrationOperatorCommands.AbandonedRow(MigrationCategoryIds.EventLog, harness.Now));
        harness.Source.Unsupported.Add(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        await harness.Run();
        var rows = await harness.Store.ReadAll();
        var events = harness.DomainEvents.RaisedEvents.Count;
        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Waiting));
            Assert.That(await harness.Store.ReadAll(), Is.EqualTo(rows), "an idempotent restart writes no row");
            Assert.That(harness.DomainEvents.RaisedEvents, Has.Count.EqualTo(events));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Abandoned), "an operator's abandon is a row, so nothing starts the category again");
            Assert.That(harness.DomainEvents.RaisedEvents.OfType<MigrationCategoryStarted>().Select(@event => @event.CategoryId), Does.Not.Contain(MigrationCategoryIds.EventLog));
        }
    }

    [Test]
    public async Task A_row_another_writer_saved_first_is_not_an_error_when_a_run_starts_categories()
    {
        var inner = new InMemoryMigrationCheckpointStore();
        using var harness = new Harness(store: new StartConflictStore(inner, MigrationCategoryIds.EventLog));
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.EqualTo(OptionalCategoryCopyOutcome.Stopped));
            Assert.That(harness.Logger.Entries.Where(entry => entry.Level >= LogLevel.Error), Is.Empty);
        }
    }

    [Test]
    public async Task A_cancel_that_lands_while_the_last_batch_commits_is_cleared_when_the_copy_finishes()
    {
        using var harness = new Harness();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await harness.SeedEventLog(2);
        harness.Target.BeforeWrite = _ => harness.Readiness.CancelRequestedMarker ??= harness.Now;

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Finished));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.Null, "every category settled before the cancel could abandon one, so the request is spent");
            Assert.That(harness.DomainEvents.RaisedEvents.OfType<MigrationCancelled>(), Is.Empty);
        }
    }

    [TestCase(MigrationCategoryState.Complete, false, OptionalCategoryCopyOutcome.Finished)]
    [TestCase(MigrationCategoryState.InProgress, true, OptionalCategoryCopyOutcome.Cancelled)]
    [TestCase(MigrationCategoryState.Paused, false, OptionalCategoryCopyOutcome.Waiting)]
    public async Task A_run_that_ends_without_beginning_clears_the_stop_an_earlier_run_left(MigrationCategoryState state, bool cancelRequested, OptionalCategoryCopyOutcome expected)
    {
        using var harness = new Harness();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, state));
        harness.Coordinator.BeginRun(CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        harness.Coordinator.EndRun(MigrationCopierRunState.Stopped, "The RavenDB migration source could not be opened");
        var stopped = harness.Coordinator.Snapshot;
        harness.Readiness.CancelRequestedMarker = cancelRequested ? harness.Now : null;

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(expected));
            Assert.That(harness.Coordinator.Snapshot, Is.EqualTo(stopped with { RunState = MigrationCopierRunState.Idle, LastError = null }),
                "the earlier run's error is no longer what the copier is doing, and that run's times stay");
        }
    }

    [Test]
    public async Task A_pause_mid_category_keeps_the_committed_cursor_and_the_resume_sends_no_row_twice()
    {
        using var harness = new Harness();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        var ids = await harness.SeedEventLog(6);
        harness.Target.DefaultBatchSize = 2;
        var api = harness.Api();
        Task<Contracts.MigrationActionResponse>? pausing = null;
        harness.Target.BeforeWrite = checkpoint =>
        {
            if (MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) && cursor.SourceId == ids[3])
            {
                pausing = api.Pause(MigrationCategoryIds.EventLog);
            }
        };

        var interrupted = await harness.Run();
        var paused = await pausing!.WaitAsync(Patience);
        var afterPause = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(interrupted, Is.EqualTo(OptionalCategoryCopyOutcome.Interrupted));
            Assert.That(paused.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(afterPause!.State, Is.EqualTo(MigrationCategoryState.Paused));
            Assert.That(MigrationDateCursor.Parse(afterPause.Cursor!).SourceId, Is.EqualTo(ids[3]), "the batch the stop landed in commits before the pause is saved");
            Assert.That(afterPause.CopiedCount, Is.EqualTo(4));
            Assert.That(afterPause.LastError, Is.Null);
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Idle));
        }

        harness.Target.BeforeWrite = null;
        Assert.That(await harness.Run(), Is.EqualTo(OptionalCategoryCopyOutcome.Waiting), "a Paused category is not copied until it is resumed");

        var resumed = await api.Resume(MigrationCategoryIds.EventLog);
        var finished = await harness.Run();
        var afterResume = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(finished, Is.EqualTo(OptionalCategoryCopyOutcome.Finished));
            Assert.That(afterResume!.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(afterResume.CopiedCount, Is.EqualTo(6));
            Assert.That(harness.Target.RowsHandedToWrite(MigrationCategoryIds.EventLog).Select(row => row.SourceId), Is.Unique.And.EquivalentTo(ids),
                "the resume reads after the committed cursor, so no row is sent twice and none is missed");
        }
    }

    [Test]
    public async Task A_category_started_before_the_one_it_must_follow_waits_without_stopping_the_copier()
    {
        using var harness = new Harness();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments);
        harness.Source.Unsupported.Add(MigrationCategoryIds.UnresolvedFailedMessages);
        await harness.Store.Upsert(MigrationOperatorCommands.StartRow(MigrationCategoryIds.GroupComments, harness.Now, copiesFrom: null));

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Waiting), "the category it follows can still be started");
            Assert.That((await harness.Store.Read(MigrationCategoryIds.GroupComments))!.State, Is.EqualTo(MigrationCategoryState.Blocked));
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Idle), "waiting for a category nobody has started yet is not an error to show");
            Assert.That(harness.Coordinator.Snapshot.LastError, Is.Null);
        }
    }

    [Test]
    public async Task A_set_cancel_marker_abandons_every_optional_category_left_before_a_source_is_created()
    {
        using var harness = new Harness();
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete));
        var copying = await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress) with
        {
            Cursor = "EventLogItem/40",
            CopiedCount = 40,
            SkippedCount = 2,
            SkipReasons = new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.BlankGroupComment] = 2 },
            StartedAt = Start.UtcDateTime.AddHours(-1),
            LastError = "The RavenDB migration source could not be opened"
        });
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Paused));
        var unknown = await harness.Store.Upsert(Checkpoint("SomeCategoryFromANewerBuild", MigrationCategoryState.InProgress));
        harness.Readiness.CancelRequestedMarker = harness.Now;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));

        var outcome = await harness.Run();

        var eventLog = await harness.Store.Read(MigrationCategoryIds.EventLog);
        var cancelled = harness.DomainEvents.RaisedEvents.OfType<MigrationCancelled>().Single();
        string[] optional = [MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments, MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Cancelled));
            Assert.That(eventLog, Is.EqualTo(copying with { State = MigrationCategoryState.Abandoned, SettledAt = harness.Now, Version = copying.Version + 1 }),
                "an abandon keeps the cursor, the counts, the skip reasons and the last error, so status and verify still say what the copy did");
            foreach (var categoryId in optional)
            {
                var row = await harness.Store.Read(categoryId);
                Assert.That(row?.State, Is.EqualTo(MigrationCategoryState.Abandoned), $"{categoryId}: started, paused or never started, every optional category left is given up");
                Assert.That(row?.SettledAt, Is.EqualTo(harness.Now), categoryId);
            }

            Assert.That(await harness.Store.Read(unknown.CategoryId), Is.EqualTo(unknown), "an id this build does not know counts as required and is not the cancel's to abandon");
            Assert.That((await harness.Store.Read(MigrationCategoryIds.KnownEndpoints))!.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.Null);
            Assert.That(cancelled.CancelledAt, Is.EqualTo(harness.Now));
            Assert.That(cancelled.AbandonedCategoryIds, Is.EqualTo(optional), "registry order");
            Assert.That(cancelled.CopiedCount, Is.EqualTo(40));
            Assert.That(cancelled.SkippedCount, Is.EqualTo(2));
            Assert.That(harness.SourceFactory.Created, Is.Zero);
        }
    }

    [Test]
    public async Task A_host_stop_during_a_run_is_a_cancellation_and_records_no_stop()
    {
        using var harness = new Harness();
        var ids = await harness.SeedEventLog(6);
        using var host = new CancellationTokenSource();
        harness.Target.DefaultBatchSize = 2;
        harness.Target.BeforeWrite = checkpoint =>
        {
            if (MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) && cursor.SourceId == ids[1])
            {
                host.Cancel();
            }
        };

        Assert.That(async () => await harness.Run(host.Token), Throws.InstanceOf<OperationCanceledException>(), "a shutdown propagates to the copier, which knows it is not an error");

        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.InProgress));
            Assert.That(MigrationDateCursor.Parse(row.Cursor!).SourceId, Is.EqualTo(ids[1]));
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.Not.EqualTo(MigrationCopierRunState.Stopped));
            Assert.That(harness.Coordinator.Snapshot.LastError, Is.Null);
            Assert.That(harness.Logger.Entries.Where(entry => entry.Level >= LogLevel.Error), Is.Empty);
        }
    }

    [Test]
    public async Task A_version_conflict_during_the_abandon_leaves_the_marker_and_the_remaining_rows()
    {
        var store = new InMemoryMigrationCheckpointStore();
        using var harness = new Harness(new ConflictingStore(store, MigrationCategoryIds.ArchivedAndResolvedFailedMessages));
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress));
        var archived = await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted));
        harness.Readiness.CancelRequestedMarker = harness.Now;

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Stopped));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Abandoned), "the rows before the conflict stay abandoned");
            Assert.That(await harness.Store.Read(MigrationCategoryIds.ArchivedAndResolvedFailedMessages), Is.EqualTo(archived));
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.Not.Null, "the intent stays recorded, so the next run or the next start carries the cancel out");
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Stopped));
            Assert.That(harness.Coordinator.Snapshot.LastError, Does.Contain("another writer"));
            Assert.That(harness.DomainEvents.RaisedEvents, Is.Empty, "a cancel that did not finish must not be announced as done");
            Assert.That(harness.Logger.Entries.Single(entry => entry.Level == LogLevel.Error).Exception, Is.InstanceOf<MigrationCheckpointConflictException>());
        }
    }

    [Test]
    public async Task A_category_that_stayed_copying_on_an_error_stops_the_run_with_that_error()
    {
        using var harness = new Harness();
        await harness.SeedEventLog(2);
        harness.Target.FailOnCallNumber = 1;

        var outcome = await harness.Run();
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Stopped));
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.InProgress));
            Assert.That(row.LastError, Does.Contain("Simulated failure on write 1"));
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Stopped));
            Assert.That(harness.Coordinator.Snapshot.LastError, Is.EqualTo(row.LastError), "the status API shows the row's error as the reason the copier stopped");
        }
    }

    [Test]
    public async Task A_category_whose_save_fails_stops_the_run_only_after_the_categories_behind_it_have_copied()
    {
        var store = new FailingSavesStore(new InMemoryMigrationCheckpointStore(), MigrationCategoryIds.EventLog, new InvalidOperationException("Simulated failure saving EventLog"));
        using var harness = new Harness(store);
        var archived = await harness.StartEventLogAndArchive();

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Stopped));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.ArchivedAndResolvedFailedMessages))!.State, Is.EqualTo(MigrationCategoryState.Complete), "the event log copies first, and its failure must not hold back the archive");
            Assert.That(harness.Target.RowsHandedToWrite(MigrationCategoryIds.ArchivedAndResolvedFailedMessages).Select(row => row.SourceId), Is.EquivalentTo(archived));
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Stopped));
            Assert.That(harness.Coordinator.Snapshot.LastError, Is.EqualTo("Simulated failure saving EventLog"));
        }
    }

    [Test]
    public async Task A_category_paused_by_another_writer_while_it_copies_stays_paused_and_the_categories_behind_it_copy()
    {
        var inner = new InMemoryMigrationCheckpointStore();
        var store = new FailingSavesStore(inner, MigrationCategoryIds.EventLog, new MigrationCheckpointConflictException("Checkpoint EventLog was saved by another writer."),
            beforeFailing: async () => await inner.Upsert(MigrationOperatorCommands.PauseRow((await inner.Read(MigrationCategoryIds.EventLog))!)));
        using var harness = new Harness(store);
        var archived = await harness.StartEventLogAndArchive();

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Waiting), "the Paused event log is still to copy");
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Paused));
            Assert.That(harness.Target.RowsHandedToWrite(MigrationCategoryIds.ArchivedAndResolvedFailedMessages).Select(row => row.SourceId), Is.EquivalentTo(archived));
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Idle), "a pause is not an error to show");
            Assert.That(harness.Coordinator.Snapshot.LastError, Is.Null);
        }
    }

    [Test]
    public async Task A_source_that_cannot_open_stops_the_run_and_records_the_outage_on_the_rows()
    {
        var source = new InMemoryMigrationSource();
        using var harness = new Harness(source: new UnopenableSource(source, new InvalidOperationException("RavenDB is unreachable")));
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted));

        var outcome = await harness.Run();
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Stopped));
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.NotStarted));
            Assert.That(row.LastError, Does.Contain("RavenDB is unreachable"));
            Assert.That(harness.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Stopped));
            Assert.That(harness.Coordinator.Snapshot.LastError, Is.EqualTo("RavenDB is unreachable"));
            Assert.That(harness.Logger.Entries.Single(entry => entry.Level == LogLevel.Error).Message, Does.Contain("cannot open its source"));
        }
    }

    [Test]
    public async Task A_run_whose_source_checks_refuse_signals_its_engine_stopped_before_the_source_is_disposed()
    {
        var source = new RefusingSource(new InMemoryMigrationSource(), new InvalidOperationException("The RavenDB index EventLogItems/ByRaisedAt is missing"));
        using var harness = new Harness(source: source);
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted));

        var run = harness.Run();
        await source.DisposeStarted.WaitAsync(Patience);
        var stoppedWhileDisposing = await harness.Coordinator.StopRun(TimeSpan.Zero);
        source.FinishDisposing();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stoppedWhileDisposing, Is.True, "disposing an embedded source takes as long as its shutdown, so an action waiting for the engine must not wait for that too");
            Assert.That(await run.WaitAsync(Patience), Is.EqualTo(OptionalCategoryCopyOutcome.Stopped));
            Assert.That(harness.Coordinator.Snapshot.LastError, Does.Contain("EventLogItems/ByRaisedAt is missing"));
        }
    }

    [Test]
    public async Task A_run_does_not_begin_while_an_action_holds_the_rows()
    {
        using var harness = new Harness();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await harness.SeedEventLog(2);
        var held = await harness.Coordinator.Exclusive();

        var run = harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.IsCompleted, Is.False, "an action decides on the rows first, so the run must read them after it");
            Assert.That(harness.SourceFactory.Created, Is.Zero);
            Assert.That(harness.Coordinator.Snapshot.StartedAt, Is.Null);
        }

        held.Dispose();

        Assert.That(await run.WaitAsync(Patience), Is.EqualTo(OptionalCategoryCopyOutcome.Finished));
    }

    [Test]
    public async Task A_run_signals_its_engine_stopped_before_it_waits_for_the_rows()
    {
        using var harness = new Harness();
        var ids = await harness.SeedEventLog(6);
        harness.Target.DefaultBatchSize = 2;
        IDisposable? held = null;
        Task<bool>? stopping = null;
        harness.Target.BeforeWrite = checkpoint =>
        {
            if (MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) && cursor.SourceId == ids[1])
            {
                held = harness.Coordinator.Exclusive().GetAwaiter().GetResult();
                stopping = harness.Coordinator.StopRun(Patience);
            }
        };

        var run = harness.Run();
        await WaitUntil(() => stopping is not null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await stopping!.WaitAsync(Patience), Is.True, "an action holds the rows while it waits for the engine, so waiting for the rows first would deadlock");
            Assert.That(run.IsCompleted, Is.False, "the run's decision about its outcome waits for the rows");
        }

        held!.Dispose();

        Assert.That(await run.WaitAsync(Patience), Is.EqualTo(OptionalCategoryCopyOutcome.Interrupted));
    }

    [Test]
    public async Task A_reopen_that_lands_before_the_run_decides_it_is_finished_keeps_the_loop_going()
    {
        using var harness = new Harness();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        var ids = await harness.SeedEventLog(4);
        harness.Target.DefaultBatchSize = 2;
        var archived = await harness.Store.Upsert(ArchivedDone);
        IDisposable? held = null;
        harness.Target.BeforeWrite = checkpoint =>
        {
            if (MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) && cursor.SourceId == ids[1])
            {
                held = harness.Coordinator.Exclusive().GetAwaiter().GetResult();
            }
        };

        var run = harness.Run();
        await WaitUntil(() => held is not null && harness.Coordinator.Snapshot.StoppedAt is not null);
        await harness.Store.Upsert(MigrationOperatorCommands.MoveCopiesFromRow(archived, Day(10), harness.Now));
        held!.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await run.WaitAsync(Patience), Is.EqualTo(OptionalCategoryCopyOutcome.Waiting),
                "the copy ran out of rows to copy, but the reopened category is outstanding, and a Finished run would leave it until a restart");
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Complete));
        }
    }

    [Test]
    public async Task A_date_moved_while_a_category_copies_applies_from_the_next_run_and_no_row_is_sent_twice()
    {
        using var harness = new Harness();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        var ids = harness.SeedEventLogDated(Day(18), Day(17), Day(16), Day(15), Day(14), Day(13));
        await harness.Store.Upsert(MigrationOperatorCommands.StartRow(MigrationCategoryIds.EventLog, harness.Now, copiesFrom: null));
        harness.Target.DefaultBatchSize = 2;
        var api = harness.Api();
        Task<Contracts.MigrationCopiesFromResponse>? changing = null;
        harness.Target.BeforeWrite = checkpoint =>
        {
            if (MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) && cursor.SourceId == ids[1])
            {
                changing = api.ChangeCopiesFrom(MigrationCategoryIds.EventLog, Day(15).Date);
            }
        };

        var stopped = await harness.Run();
        harness.Target.BeforeWrite = null;
        var response = await changing!.WaitAsync(Patience);
        var afterChange = await harness.Store.Read(MigrationCategoryIds.EventLog);
        await harness.Coordinator.WaitForResume(CancellationToken.None).WaitAsync(Patience);
        var next = await harness.Run();
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.EqualTo(OptionalCategoryCopyOutcome.Interrupted));
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed));
            Assert.That(MigrationDateCursor.Parse(afterChange!.Cursor!).SourceId, Is.EqualTo(ids[1]), "the date was saved once the engine had stopped at its committed cursor");
            Assert.That(next, Is.EqualTo(OptionalCategoryCopyOutcome.Finished));
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(row.CopiesFrom, Is.EqualTo(Day(15).Date));
            Assert.That(harness.Source.NewestFirstReads[^1], Is.EqualTo((MigrationCategoryIds.EventLog, (MigrationDateCursor?)MigrationDateCursor.Parse(afterChange.Cursor!), (DateTime?)Day(15).Date)),
                "the next run hands the reader the new date with the committed cursor");
            Assert.That(harness.Target.RowsHandedToWrite(MigrationCategoryIds.EventLog).Select(row => row.SourceId), Is.Unique.And.EquivalentTo(ids[..4]),
                "rows older than the new date are not copied, and no row is sent twice");
        }
    }

    [Test]
    public async Task A_run_selects_its_categories_from_the_registry_and_the_copyable_rule()
    {
        using var harness = new Harness();
        harness.Source.Unsupported.Add(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        await harness.SeedEventLog(2);
        var archived = await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted));
        var unknown = await harness.Store.Upsert(Checkpoint("SomeCategoryFromANewerBuild", MigrationCategoryState.InProgress));

        var outcome = await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Waiting), "the archived category is outstanding and a cancel still has to reach it");
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(await harness.Store.Read(archived.CategoryId), Is.EqualTo(archived), "this build has no reader for it");
            Assert.That(await harness.Store.Read(unknown.CategoryId), Is.EqualTo(unknown), "an id this build does not know is not the background copy's");
            Assert.That(harness.Source.NewestFirstReads.Select(read => read.CategoryId), Is.All.EqualTo(MigrationCategoryIds.EventLog));
        }
    }

    [Test]
    public async Task An_exhausted_row_settles_before_the_target_or_the_source_opens()
    {
        using var harness = new Harness(source: new UnopenableSource(new InMemoryMigrationSource(), new InvalidOperationException("RavenDB is unreachable")));
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        var exhausted = await harness.Store.Upsert(EventLogPassedItsDate);
        await harness.Store.Upsert(ArchivedDone);

        var outcome = await harness.Run();
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo(OptionalCategoryCopyOutcome.Finished), "a later date behind the cursor finishes the category even while RavenDB is down");
            Assert.That(row, Is.EqualTo(exhausted with { State = MigrationCategoryState.Complete, LastError = null, SettledAt = harness.Now, Version = exhausted.Version + 1 }));
            Assert.That(harness.Coordinator.Snapshot.StartedAt, Is.Null, "no run began, so nothing opened the source");
            Assert.That(harness.Logger.Entries.Where(entry => entry.Level >= LogLevel.Error), Is.Empty);
        }
    }

    [Test]
    public async Task A_run_reports_each_category_with_the_rows_its_checkpoint_had_accounted_for()
    {
        using var harness = new Harness();
        var ids = harness.SeedEventLogDated(Day(18), Day(17), Day(16));
        await harness.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress) with
        {
            Cursor = new MigrationDateCursor(Day(18), ids[0]).ToString(),
            CopiedCount = 40,
            SkippedCount = 2,
            AlreadyPresentCount = 3,
            StartedAt = StartedAt,
            StartedWindowSeconds = WindowBackTo(Day(5).Date)
        });
        MigrationCopierSnapshot? reported = null;
        harness.Target.BeforeWrite = _ => reported ??= harness.Coordinator.Snapshot;

        await harness.Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reported!.CurrentCategoryId, Is.EqualTo(MigrationCategoryIds.EventLog));
            Assert.That(reported.ProcessedAtCategoryStart, Is.EqualTo(45), "the rate counts only what this run accounts for");
            Assert.That(reported.CategoryStartedAt, Is.EqualTo(harness.Now));
        }
    }

    static DateTime Day(int day) => new(2026, 11, day, 12, 0, 0, DateTimeKind.Utc);

    static readonly DateTime StartedAt = Start.UtcDateTime.AddHours(-2);

    static long WindowBackTo(DateTime copiesFrom) => (StartedAt.Ticks - copiesFrom.Ticks) / TimeSpan.TicksPerSecond;

    static MigrationCheckpoint ArchivedDone => new(
        MigrationCategoryIds.ArchivedAndResolvedFailedMessages,
        MigrationCategoryState.Complete,
        new MigrationDateCursor(Day(17), "FailedMessages/2").ToString(),
        2,
        0,
        2,
        null,
        StartedAt,
        Start.UtcDateTime.AddHours(-1),
        Start.UtcDateTime.AddHours(-1),
        null,
        StartedWindowSeconds: WindowBackTo(Day(14).Date));

    static MigrationCheckpoint EventLogPassedItsDate => new(
        MigrationCategoryIds.EventLog,
        MigrationCategoryState.InProgress,
        new MigrationDateCursor(Day(14), "EventLogItem/9").ToString(),
        9,
        0,
        12,
        null,
        StartedAt,
        Start.UtcDateTime.AddHours(-1),
        null,
        "The RavenDB migration source could not be opened",
        StartedWindowSeconds: WindowBackTo(Day(15).Date));

    static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.Add(Patience);
        while (!condition())
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the condition never held");
            await Task.Delay(10);
        }
    }

    static MigrationCheckpoint Checkpoint(string categoryId, MigrationCategoryState state) =>
        new(categoryId, state, null, 0, 0, null, null, null, null, null, null);

    static Settings NewSettings() =>
        new(transportType: "LearningTransport", storageType: "SQLServer", errorRetentionPeriod: TimeSpan.FromDays(10));

    sealed class Harness : IDisposable
    {
        public Harness(IMigrationCheckpointStore? store = null, IMigrationSource? source = null)
        {
            Store = store ?? new InMemoryMigrationCheckpointStore();
            Target = new InMemoryMigrationTarget(Store);
            Readiness = new InMemoryMigrationTargetReadiness(Clock);
            Coordinator = new MigrationCopierCoordinator(Clock);
            SourceFactory = new InMemoryMigrationSourceFactory(source ?? Source);
            Services = new ServiceCollection()
                .AddSingleton(Store)
                .AddSingleton<IMigrationTarget>(Target)
                .AddSingleton<IMigrationTargetReadiness>(Readiness)
                .AddSingleton<TimeProvider>(Clock)
                .AddSingleton<AllowUnreleasedMigration>()
                .AddSingleton(NewSettings())
                .AddSingleton<ILogger<MigrationEngine>>(NullLogger<MigrationEngine>.Instance)
                .AddSingleton<IDomainEvents>(DomainEvents)
                .BuildServiceProvider();
        }

        public FakeTimeProvider Clock { get; } = new(Start);
        public IMigrationCheckpointStore Store { get; }
        public InMemoryMigrationSource Source { get; } = new();
        public InMemoryMigrationTarget Target { get; }
        public InMemoryMigrationTargetReadiness Readiness { get; }
        public MigrationCopierCoordinator Coordinator { get; }
        public InMemoryMigrationSourceFactory SourceFactory { get; }
        public FakeDomainEvents DomainEvents { get; } = new();
        public CapturingLogger Logger { get; } = new();
        public ServiceProvider Services { get; }
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;

        public async Task AbandonOptionalCategoriesExcept(params string[] categoryIds)
        {
            foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional && !categoryIds.Contains(category.Id)))
            {
                await Store.Upsert(MigrationOperatorCommands.AbandonedRow(category.Id, Now));
            }
        }

        public async Task<string[]> SeedEventLog(int count)
        {
            var ids = Enumerable.Range(1, count).Select(index => $"EventLogItem/{index}").ToArray();
            Source.Seed(MigrationCategoryIds.EventLog, [.. ids.Select(id => new MigrationRow(id, new object(), new Dictionary<string, object?>()))]);
            await Store.Upsert(MigrationOperatorCommands.StartRow(MigrationCategoryIds.EventLog, Now, copiesFrom: null));
            return ids;
        }

        public string[] SeedEventLogDated(params DateTime[] dates)
        {
            var ids = Enumerable.Range(1, dates.Length).Select(index => $"EventLogItem/{index}").ToArray();
            Source.SeedDated(MigrationCategoryIds.EventLog, [.. dates.Select((at, index) => (at, new MigrationRow(ids[index], new object(), new Dictionary<string, object?>())))]);
            return ids;
        }

        public string[] SeedArchived(params (DateTime At, string SourceId)[] rows)
        {
            foreach (var (_, sourceId) in rows)
            {
                Source.SetBody(sourceId, new MigrationBody(new byte[] { 1 }, "text/plain"));
            }

            Source.SeedDated(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, [.. rows.Select(row => (row.At, new MigrationRow(row.SourceId, new object(), new Dictionary<string, object?>())))]);
            return [.. rows.Select(row => row.SourceId)];
        }

        public async Task<string[]> StartEventLogAndArchive()
        {
            await AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
            await SeedEventLog(2);
            var archived = SeedArchived((Day(17), "FailedMessages/1"), (Day(16), "FailedMessages/2"));
            await Store.Upsert(MigrationOperatorCommands.StartRow(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, Now, copiesFrom: null));
            return archived;
        }

        public MigrationApi Api() => new(Services, NewSettings(), SourceFactory, Coordinator, DomainEvents, Clock, NullLogger<MigrationApi>.Instance);

        public Task<OptionalCategoryCopyOutcome> Run(CancellationToken cancellationToken = default) =>
            OptionalCategoryCopyRun.Run(Services, SourceFactory, Coordinator, Logger, cancellationToken);

        public void Dispose()
        {
            Coordinator.Dispose();
            Services.Dispose();
        }
    }

    sealed class ConflictingStore(IMigrationCheckpointStore inner, string conflictingCategoryId) : IMigrationCheckpointStore
    {
        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => inner.ReadAll(cancellationToken);

        public Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default) => inner.Read(categoryId, cancellationToken);

        public Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default) =>
            checkpoint.CategoryId == conflictingCategoryId && checkpoint.State == MigrationCategoryState.Abandoned
                ? throw new MigrationCheckpointConflictException($"Checkpoint {checkpoint.CategoryId} was saved by another writer.")
                : inner.Upsert(checkpoint, cancellationToken);
    }

    sealed class StartConflictStore(IMigrationCheckpointStore inner, string conflictingCategoryId) : IMigrationCheckpointStore
    {
        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => inner.ReadAll(cancellationToken);

        public Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default) => inner.Read(categoryId, cancellationToken);

        public async Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (checkpoint.CategoryId == conflictingCategoryId && checkpoint.State == MigrationCategoryState.NotStarted && checkpoint.Version == 0 && await inner.Read(checkpoint.CategoryId, cancellationToken) is null)
            {
                await inner.Upsert(checkpoint, cancellationToken);
                throw new MigrationCheckpointConflictException($"Checkpoint {checkpoint.CategoryId} was saved by another writer.");
            }

            return await inner.Upsert(checkpoint, cancellationToken);
        }
    }

    // A start writes NotStarted, so only the copier's saves fail.
    sealed class FailingSavesStore(IMigrationCheckpointStore inner, string failingCategoryId, Exception failure, Func<Task>? beforeFailing = null) : IMigrationCheckpointStore
    {
        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => inner.ReadAll(cancellationToken);

        public Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default) => inner.Read(categoryId, cancellationToken);

        public async Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (checkpoint.CategoryId != failingCategoryId || checkpoint.State == MigrationCategoryState.NotStarted)
            {
                return await inner.Upsert(checkpoint, cancellationToken);
            }

            if (beforeFailing is not null)
            {
                await beforeFailing();
            }

            throw failure;
        }
    }

    sealed class FailingTotalStore(IMigrationCheckpointStore inner, string failingCategoryId) : IMigrationCheckpointStore
    {
        public int Failures { get; private set; }

        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => inner.ReadAll(cancellationToken);

        public Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default) => inner.Read(categoryId, cancellationToken);

        public Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            if (Failures == 0 && checkpoint.CategoryId == failingCategoryId && checkpoint.SourceTotal is not null)
            {
                Failures++;
                throw new InvalidOperationException("A transport-level error has occurred when sending the request to the server.");
            }

            return inner.Upsert(checkpoint, cancellationToken);
        }
    }

    sealed class RefusingSource(IMigrationSource inner, Exception refusal) : IMigrationSource
    {
        readonly TaskCompletionSource disposeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource disposeFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DisposeStarted => disposeStarted.Task;

        public void FinishDisposing() => disposeFinished.TrySetResult();

        public Task Open(CancellationToken cancellationToken = default) => inner.Open(cancellationToken);

        public IReadOnlyList<IMigrationStartupCheck> ContributedChecks(MigrationCategoryKind copying) => [new RefusingCheck(refusal)];

        public IReadOnlyList<MigrationSettingValue> Configuration => inner.Configuration;

        public Task<string> Version(CancellationToken cancellationToken = default) => inner.Version(cancellationToken);

        public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default) => inner.Count(category, cancellationToken);

        public IAsyncEnumerable<MigrationBatch> Read(MigrationCategory category, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) =>
            inner.Read(category, resumeAfter, batchSize, cancellationToken);

        public IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationCategory category, MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default) =>
            inner.ReadNewestFirst(category, resumeAfter, copiesFrom, batchSize, cancellationToken);

        public Task<long?> EstimateCount(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken = default) => inner.EstimateCount(category, copiesFrom, cancellationToken);

        public Task<MigrationBody?> ReadBody(MigrationCategory category, string sourceId, CancellationToken cancellationToken = default) => inner.ReadBody(category, sourceId, cancellationToken);

        public IReadOnlyCollection<string> SupportedCategoryIds => inner.SupportedCategoryIds;

        public IReadOnlyDictionary<string, Type> DocumentTypes => inner.DocumentTypes;

        public async ValueTask DisposeAsync()
        {
            disposeStarted.TrySetResult();
            await disposeFinished.Task;
            await inner.DisposeAsync();
        }
    }

    sealed class RefusingCheck(Exception refusal) : IMigrationStartupCheck
    {
        public string Name => "the indexes the background copy walks are deployed";

        public Task Run(CancellationToken cancellationToken = default) => Task.FromException(refusal);
    }

    sealed class UnopenableSource(IMigrationSource inner, Exception failure) : IMigrationSource
    {
        public Task Open(CancellationToken cancellationToken = default) => throw failure;

        public IReadOnlyList<IMigrationStartupCheck> ContributedChecks(MigrationCategoryKind copying) => inner.ContributedChecks(copying);

        public IReadOnlyList<MigrationSettingValue> Configuration => inner.Configuration;

        public Task<string> Version(CancellationToken cancellationToken = default) => inner.Version(cancellationToken);

        public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default) => inner.Count(category, cancellationToken);

        public IAsyncEnumerable<MigrationBatch> Read(MigrationCategory category, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) =>
            inner.Read(category, resumeAfter, batchSize, cancellationToken);

        public IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationCategory category, MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default) =>
            inner.ReadNewestFirst(category, resumeAfter, copiesFrom, batchSize, cancellationToken);

        public Task<long?> EstimateCount(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken = default) => inner.EstimateCount(category, copiesFrom, cancellationToken);

        public Task<MigrationBody?> ReadBody(MigrationCategory category, string sourceId, CancellationToken cancellationToken = default) => inner.ReadBody(category, sourceId, cancellationToken);

        public IReadOnlyCollection<string> SupportedCategoryIds => inner.SupportedCategoryIds;

        public IReadOnlyDictionary<string, Type> DocumentTypes => inner.DocumentTypes;

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
