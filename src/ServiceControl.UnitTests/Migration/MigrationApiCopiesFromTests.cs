#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Migration;
using ServiceControl.Persistence.DataMigration;
using Contracts = ServiceControl.Api.Contracts;

[TestFixture]
class MigrationApiCopiesFromTests
{
    static readonly TimeSpan Patience = MigrationApiHarness.Patience;
    static readonly DateTime HostOpened = new(2026, 11, 18, 1, 12, 40, DateTimeKind.Utc);
    static readonly DateTime StartedAt = HostOpened.AddSeconds(5);
    static readonly DateTime ArchivedFromWindow = StartedAt.AddDays(-10);
    static readonly DateTime EventLogFromWindow = StartedAt.AddDays(-14);
    static readonly DateTime Later = new(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc);

    [TestCase("RetryBatchHistory")]
    [TestCase(MigrationCategoryIds.UnresolvedFailedMessages)]
    public async Task Changing_the_date_of_a_category_without_a_window_is_not_found(string categoryId)
    {
        using var harness = await Harness();
        await Seed(harness, Archived(MigrationCategoryState.InProgress));

        var response = await harness.Api.ChangeCopiesFrom(categoryId, Later);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.NoSuchCategory));
            Assert.That(response.Reason, Is.EqualTo($"{categoryId} does not copy from a date, so it has no date to change."));
            Assert.That(response.Status, Is.Not.Null, "a refusal carries the status, so the client can repaint");
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
        }
    }

    [Test]
    public async Task A_date_after_the_category_started_is_invalid()
    {
        using var harness = await Harness(hostOpenedAt: StartedAt.AddHours(1));
        await Seed(harness, Archived(MigrationCategoryState.InProgress));

        var response = await harness.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, StartedAt.AddSeconds(1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.InvalidCopiesFrom));
            Assert.That(response.Reason, Is.EqualTo("ArchivedAndResolvedFailedMessages started at 2026-11-18T01:12:45Z, so it cannot copy from a later date."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero, "the date is stored as a window back from the start");
        }
    }

    [Test]
    public async Task Changing_a_date_once_the_copy_is_finished_is_refused()
    {
        using var harness = await Harness();
        await Seed(harness, EventLog(MigrationCategoryState.Complete));
        await Seed(harness, Archived(MigrationCategoryState.Abandoned));

        var response = await harness.Api.ChangeCopiesFrom(MigrationCategoryIds.EventLog, Later);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.CopyFinished));
            Assert.That(response.Reason, Is.EqualTo("The background copy is finished, so its dates can no longer change."));
            Assert.That(response.Status!.Phase, Is.EqualTo(Contracts.MigrationPhase.Finished));
            Assert.That(harness.UpsertsByTheApi, Is.Zero, "the operator may already have retired RavenDB");
        }
    }

    [Test]
    public async Task A_date_without_a_utc_kind_is_invalid()
    {
        using var harness = await Harness();
        await Seed(harness, Archived(MigrationCategoryState.InProgress));

        var response = await harness.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, new DateTime(2026, 11, 12, 0, 0, 0, DateTimeKind.Unspecified));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.InvalidCopiesFrom));
            Assert.That(response.Reason, Is.EqualTo("The date must be a UTC time, such as 2026-10-01T00:00:00Z."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero, "a time without a zone could be any of 24 hours");
        }
    }

    [Test]
    public async Task A_date_with_an_offset_is_stored_as_utc_at_whole_seconds()
    {
        using var harness = await Harness();
        await Seed(harness, Archived(MigrationCategoryState.InProgress));
        var boundFromAnOffset = new DateTimeOffset(2026, 11, 12, 2, 0, 0, 750, TimeSpan.FromHours(2)).LocalDateTime;

        var response = await harness.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, boundFromAnOffset);
        var row = await harness.Store.Read(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed));
            Assert.That(row!.CopiesFrom, Is.EqualTo(Later), "both SQL providers read back exactly a whole second, so a repeated request is recognised as unchanged");
            Assert.That(row.CopiesFrom!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
        }
    }

    [Test]
    public async Task A_date_after_the_latest_is_invalid()
    {
        using var harness = await Harness();
        await Seed(harness, Archived(MigrationCategoryState.InProgress));

        var response = await harness.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, HostOpened.AddSeconds(1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.InvalidCopiesFrom));
            Assert.That(response.Reason, Is.EqualTo("ArchivedAndResolvedFailedMessages can copy from 2026-11-18T01:12:40Z at the latest, when ServiceControl first opened on SQL. RavenDB holds no newer rows."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
        }
    }

    [Test]
    public async Task A_date_at_the_latest_is_accepted_when_the_host_opened_at_a_fraction_of_a_second_and_the_earliest_is_capped()
    {
        using var harness = await Harness(hostOpenedAt: HostOpened.AddTicks(5_000_000));
        await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.Clock.Advance(TimeSpan.FromDays(12));

        var status = await harness.Api.GetStatus(includeErrors: true);
        var range = status.Categories.Single(category => category.CategoryId == MigrationCategoryIds.ArchivedAndResolvedFailedMessages).CopyRange!;
        var response = await harness.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, range.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(range.Earliest, Is.EqualTo(HostOpened), "every row RavenDB holds is past retention, so the earliest date is capped at the latest");
            Assert.That(range.Latest, Is.EqualTo(HostOpened));
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed), "the only date left must be one the change accepts");
            Assert.That((await harness.Store.Read(MigrationCategoryIds.ArchivedAndResolvedFailedMessages))!.CopiesFrom, Is.EqualTo(HostOpened));
        }
    }

    [Test]
    public async Task Sending_the_stored_date_again_is_unchanged_and_touches_nothing()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        var runToken = harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromDays(2));

        var response = await harness.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, ArchivedFromWindow);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Unchanged), "the stored date has drifted below the earliest date, and sending it back is still no change");
            Assert.That(response.Reason, Is.Null);
            Assert.That(response.Status, Is.Not.Null);
            Assert.That(await harness.Store.Read(row.CategoryId), Is.EqualTo(row));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
            Assert.That(runToken.IsCancellationRequested, Is.False, "no change, so no restart");
            Assert.That(waiting.IsCompleted, Is.False);
            Assert.That(harness.Events.RaisedEvents, Is.Empty);
        }
    }

    [Test]
    public async Task Moving_the_date_of_a_copying_category_stops_the_run_saves_the_row_and_wakes_the_loop()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        var runToken = harness.Coordinator.BeginRun(CancellationToken.None);
        harness.Coordinator.Report(row.CategoryId, 0);

        var changing = harness.Api.ChangeCopiesFrom(row.CategoryId, Later);
        await MigrationApiHarness.WaitUntil(() => harness.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runToken.IsCancellationRequested, Is.True);
            Assert.That(changing.IsCompleted, Is.False, "the row is the copier's while its engine runs");
            Assert.That(await harness.Store.Read(row.CategoryId), Is.EqualTo(row));
        }

        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);
        harness.Coordinator.EngineStopped();
        var response = await changing.WaitAsync(Patience);
        var saved = await harness.Store.Read(row.CategoryId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed));
            Assert.That(response.Reason, Is.Null);
            Assert.That(saved, Is.EqualTo(row with { StartedWindowSeconds = WindowBackTo(Later), SourceTotal = null, Version = row.Version + 1 }),
                "the cursor and counts stay, and the total goes because the next run reads a different range");
            Assert.That(response.Status!.Categories.Single(category => category.CategoryId == row.CategoryId).CopyRange!.CopiesFrom, Is.EqualTo(Later));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Moving_the_date_of_a_category_that_reads_again_stores_the_estimate_for_the_new_date()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.Estimates[row.CategoryId] = 777;

        var response = await harness.Api.ChangeCopiesFrom(row.CategoryId, Later);
        var saved = await harness.Store.Read(row.CategoryId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed));
            Assert.That(saved!.SourceTotal, Is.EqualTo(777));
            Assert.That(harness.EstimateCalls, Is.EqualTo(new[] { (row.CategoryId, (DateTime?)Later) }));
            Assert.That(response.Status!.Categories.Single(category => category.CategoryId == row.CategoryId).SourceTotal, Is.EqualTo(777));
        }
    }

    [Test]
    public async Task Moving_the_date_stores_no_total_when_the_source_has_no_estimate()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));

        _ = await harness.Api.ChangeCopiesFrom(row.CategoryId, Later);

        Assert.That((await harness.Store.Read(row.CategoryId))!.SourceTotal, Is.Null);
    }

    [Test]
    public async Task Moving_the_date_of_a_category_that_stays_settled_keeps_its_total_and_estimates_nothing()
    {
        using var harness = await Harness();
        var row = await Seed(harness, EventLog(MigrationCategoryState.Complete));
        harness.Estimates[row.CategoryId] = 777;

        _ = await harness.Api.ChangeCopiesFrom(row.CategoryId, Later);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await harness.Store.Read(row.CategoryId))!.SourceTotal, Is.EqualTo(row.SourceTotal));
            Assert.That(harness.EstimateCalls, Is.Empty);
        }
    }

    [Test]
    public async Task Moving_a_done_category_earlier_reopens_it_wakes_the_loop_and_raises_a_reopened_event_with_both_dates()
    {
        using var harness = await Harness();
        var row = await Seed(harness, EventLog(MigrationCategoryState.Complete));
        await Seed(harness, Archived(MigrationCategoryState.InProgress));
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);
        var midnight = new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc);

        var response = await harness.Api.ChangeCopiesFrom(row.CategoryId, midnight);
        var saved = await harness.Store.Read(row.CategoryId);
        var changed = harness.Events.RaisedEvents.OfType<MigrationCopiesFromChanged>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed));
            Assert.That(saved, Is.EqualTo(row with { State = MigrationCategoryState.InProgress, SettledAt = null, StartedWindowSeconds = WindowBackTo(midnight), SourceTotal = null, Version = row.Version + 1 }),
                "the walk continues from its cursor, so nothing is read again");
            var eventLog = response.Status!.Categories.Single(category => category.CategoryId == row.CategoryId);
            Assert.That(eventLog.OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Waiting));
            Assert.That(response.Status.Optional.Done, Is.EqualTo(2), "only the two categories that read forward are still done");
            Assert.That(changed.ChangedAt, Is.EqualTo(harness.Now));
            Assert.That(changed.CategoryId, Is.EqualTo(MigrationCategoryIds.EventLog));
            Assert.That(changed.PreviousCopiesFrom, Is.EqualTo(EventLogFromWindow));
            Assert.That(changed.CopiesFrom, Is.EqualTo(midnight));
            Assert.That(changed.Reopened, Is.True);
            Assert.That(changed.WaitsForRetry, Is.False);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Moving_the_date_of_a_retryable_failed_category_keeps_it_failed()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.Halted));

        var response = await harness.Api.ChangeCopiesFrom(row.CategoryId, Later);
        var saved = await harness.Store.Read(row.CategoryId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed));
            Assert.That(saved, Is.EqualTo(row with { StartedWindowSeconds = WindowBackTo(Later), Version = row.Version + 1 }), "a Failed category waits for a retry, which keeps the date");
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationCopiesFromChanged>().Single().WaitsForRetry, Is.True);
        }
    }

    [Test]
    public async Task A_copy_that_does_not_stop_within_the_budget_is_refused_and_woken_with_the_old_date()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var changing = harness.Api.ChangeCopiesFrom(row.CategoryId, Later);
        await MigrationApiHarness.WaitUntil(() => harness.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        harness.Clock.Advance(MigrationApi.EngineStopBudget);
        var response = await changing.WaitAsync(Patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.CopyStillStopping));
            Assert.That(response.Reason, Is.EqualTo("The background copy did not stop within 30 seconds, so the date was not changed. Try again."));
            Assert.That(await harness.Store.Read(row.CategoryId), Is.EqualTo(row));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_copy_that_finished_while_it_was_being_stopped_is_refused_and_woken()
    {
        using var harness = await Harness();
        await Seed(harness, EventLog(MigrationCategoryState.Complete));
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var changing = harness.Api.ChangeCopiesFrom(row.CategoryId, Later);
        await MigrationApiHarness.WaitUntil(() => harness.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        await harness.Store.Upsert(row with { State = MigrationCategoryState.Complete, SettledAt = StartedAt.AddHours(1) });
        harness.Coordinator.EngineStopped();
        var response = await changing.WaitAsync(Patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.CopyFinished), "the rows are judged again once the engine has stopped, because its last settle can finish the copy");
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_client_that_disconnects_while_the_copy_stops_leaves_the_loop_woken()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);
        using var client = new CancellationTokenSource();

        var changing = harness.Api.ChangeCopiesFrom(row.CategoryId, Later, client.Token);
        await MigrationApiHarness.WaitUntil(() => harness.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        client.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await changing.WaitAsync(Patience), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(await harness.Store.Read(row.CategoryId), Is.EqualTo(row));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_version_conflict_on_the_save_is_refused_and_wakes_the_loop()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.BeforeUpsert = _ => throw new MigrationCheckpointConflictException("Checkpoint ArchivedAndResolvedFailedMessages was saved by another writer.");
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var response = await harness.Api.ChangeCopiesFrom(row.CategoryId, Later);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.CheckpointConflict));
            Assert.That(response.Reason, Is.EqualTo("Another writer saved the checkpoint of ArchivedAndResolvedFailedMessages first, so the date was not changed. Only one ServiceControl main instance may run against this database."));
            Assert.That(await harness.Store.Read(row.CategoryId), Is.EqualTo(row));
            Assert.That(harness.Events.RaisedEvents, Is.Empty);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_conflict_whose_row_already_holds_the_requested_date_answers_changed_and_raises_the_event()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.BeforeUpsert = async saving =>
        {
            await harness.Store.Upsert(saving);
            throw new MigrationCheckpointConflictException("Checkpoint ArchivedAndResolvedFailedMessages was saved from version 1, but the stored row is at version 2.");
        };

        var response = await harness.Api.ChangeCopiesFrom(row.CategoryId, Later);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed), "a retried save met its own committed write after the acknowledgement was lost");
            Assert.That((await harness.Store.Read(row.CategoryId))!.CopiesFrom, Is.EqualTo(Later));
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationCopiesFromChanged>().Single().CopiesFrom, Is.EqualTo(Later));
        }
    }

    [Test]
    public async Task A_save_that_throws_after_it_was_sent_still_wakes_the_loop()
    {
        using var harness = await Harness();
        var row = await Seed(harness, EventLog(MigrationCategoryState.Complete));
        await Seed(harness, Archived(MigrationCategoryState.InProgress));
        harness.BeforeUpsert = _ => throw new TimeoutException("The database did not answer.");
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(async () => await harness.Api.ChangeCopiesFrom(row.CategoryId, new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc)), Throws.InstanceOf<TimeoutException>());
            await waiting.WaitAsync(Patience);
            Assert.That(harness.Events.RaisedEvents, Is.Empty);
        }
    }

    [Test]
    public async Task A_date_change_waits_for_an_action_that_holds_the_rows()
    {
        using var harness = await Harness();
        var row = await Seed(harness, Archived(MigrationCategoryState.InProgress));
        var held = await harness.Coordinator.Exclusive();

        var changing = harness.Api.ChangeCopiesFrom(row.CategoryId, Later);

        Assert.That(changing.IsCompleted, Is.False, "the copier decides on the rows under the same gate, so a change cannot land between its read and its decision");

        held.Dispose();

        Assert.That((await changing.WaitAsync(Patience)).Outcome, Is.EqualTo(Contracts.MigrationCopiesFromOutcome.Changed));
    }

    static async Task<MigrationApiHarness> Harness(DateTime? hostOpenedAt = null)
    {
        var harness = new MigrationApiHarness();
        harness.Readiness.HostOpenedMarker = hostOpenedAt ?? HostOpened;
        await Seed(harness, new MigrationCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.Complete, null, 40, 0, null, null, StartedAt.AddHours(-3), StartedAt.AddHours(-3), StartedAt.AddHours(-3), null));
        await Seed(harness, new MigrationCheckpoint(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete, "GroupComments/5", 5, 0, null, null, StartedAt.AddHours(-3), StartedAt.AddHours(-3), StartedAt.AddHours(-3), null));
        return harness;
    }

    static Task<MigrationCheckpoint> Seed(MigrationApiHarness harness, MigrationCheckpoint row) => harness.Store.Upsert(row with { Version = 0 });

    static MigrationCheckpoint EventLog(MigrationCategoryState state) => new(
        MigrationCategoryIds.EventLog,
        state,
        "2026-11-04T01:13:20.0000000Z EventLogItems/120012",
        120000,
        12,
        120400,
        null,
        StartedAt,
        StartedAt.AddMinutes(27),
        state == MigrationCategoryState.Complete ? StartedAt.AddMinutes(27) : null,
        null,
        StartedWindowSeconds: WindowBackTo(EventLogFromWindow));

    static MigrationCheckpoint Archived(MigrationCategoryState state) => new(
        MigrationCategoryIds.ArchivedAndResolvedFailedMessages,
        state,
        "2026-11-15T09:27:51.0000000Z FailedMessages/64283",
        64233,
        0,
        1900000,
        null,
        StartedAt,
        StartedAt.AddHours(1),
        null,
        null,
        AlreadyPresentCount: 50,
        StartedWindowSeconds: WindowBackTo(ArchivedFromWindow));

    static long WindowBackTo(DateTime copiesFrom) => MigrationCopiesFromRules.WindowFor(StartedAt, copiesFrom).WindowSeconds!.Value;
}
