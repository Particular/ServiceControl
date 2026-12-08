#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Infrastructure.DomainEvents;
using ServiceControl.Migration;
using ServiceControl.Persistence.DataMigration;
using Contracts = ServiceControl.Api.Contracts;

[TestFixture]
class MigrationApiTests
{
    static readonly TimeSpan Patience = MigrationApiHarness.Patience;
    static readonly DateTime EventLogEarliest = new(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime HostOpened = MigrationApiHarness.Start.AddHours(-1);
    const string SourceError = "The RavenDB migration source could not be opened";

    [Test]
    public async Task A_persister_without_a_checkpoint_store_reports_none()
    {
        using var harness = new MigrationApiHarness(withStore: false);

        var status = await harness.Api.GetStatus(includeErrors: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Phase, Is.EqualTo(Contracts.MigrationPhase.None));
            Assert.That(status.AvailableActions, Is.Empty);
            Assert.That(status.Categories, Is.Empty);
            Assert.That(status.Copier.RunState, Is.EqualTo(Contracts.MigrationCopierRunState.Idle));
            Assert.That(status.HostOpenedAt, Is.Null);
        }
    }

    [Test]
    public async Task A_persister_without_a_checkpoint_store_refuses_every_action_as_not_supported()
    {
        using var harness = new MigrationApiHarness(withStore: false);

        var responses = new[]
        {
            await harness.Api.Start(MigrationCategoryIds.EventLog, null),
            await harness.Api.Pause(MigrationCategoryIds.EventLog),
            await harness.Api.Resume(MigrationCategoryIds.EventLog),
            await harness.Api.Retry(MigrationCategoryIds.EventLog),
            await harness.Api.Abandon(MigrationCategoryIds.EventLog),
            await harness.Api.Cancel(),
            await harness.Api.Acknowledge()
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(responses.Select(response => response.Outcome), Is.All.EqualTo(Contracts.MigrationActionOutcome.NotSupported));
            Assert.That(responses.Select(response => response.Reason), Is.All.EqualTo(MigrationApi.NotSupportedReason));
            Assert.That(responses.Select(response => response.Status), Is.All.Null);
        }
    }

    [Test]
    public async Task A_database_with_no_rows_reports_none_and_has_nothing_to_start_or_cancel()
    {
        using var harness = new MigrationApiHarness();

        var status = await harness.Api.GetStatus(includeErrors: true);
        var start = await harness.Api.Start(MigrationCategoryIds.EventLog, null);
        var cancel = await harness.Api.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Phase, Is.EqualTo(Contracts.MigrationPhase.None));
            Assert.That(start.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(start.Reason, Is.EqualTo("No checkpoint row exists, so there is no data migration to start."));
            Assert.That(start.Status?.Phase, Is.EqualTo(Contracts.MigrationPhase.None), "a refusal still carries the status, so the client can repaint");
            Assert.That(cancel.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(cancel.Reason, Is.EqualTo("No checkpoint row exists, so there is no background copy to cancel."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.Null);
        }
    }

    [Test]
    public async Task Starting_a_windowed_category_without_a_date_copies_from_the_earliest_date_and_wakes_the_copier()
    {
        using var harness = await Migrated();
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var response = await harness.Api.Start(MigrationCategoryIds.EventLog, null);
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(response.Reason, Is.Null);
            Assert.That(row!.State, Is.EqualTo(MigrationCategoryState.NotStarted), "the copier marks the row copying when it reaches it");
            Assert.That(row.StartedAt, Is.EqualTo(harness.Now));
            Assert.That(row.CopiesFrom, Is.EqualTo(EventLogEarliest), "the start of the UTC day one event retention period ago");
            var eventLog = Category(response.Status!, MigrationCategoryIds.EventLog);
            Assert.That(eventLog.OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Waiting));
            Assert.That(eventLog.AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Pause, Contracts.MigrationAction.Abandon }));
            Assert.That(eventLog.CopyRange!.CopiesFrom, Is.EqualTo(EventLogEarliest));
            var started = harness.Events.RaisedEvents.OfType<MigrationCategoryStarted>().Single();
            Assert.That((started.StartedAt, started.CategoryId, started.CopiesFrom), Is.EqualTo((harness.Now, MigrationCategoryIds.EventLog, (DateTime?)EventLogEarliest)));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Starting_with_a_date_stores_it_as_the_window_back_from_the_start()
    {
        using var harness = await Migrated();
        var date = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);

        var response = await harness.Api.Start(MigrationCategoryIds.EventLog, date);
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(row!.StartedWindowSeconds, Is.EqualTo((long)(harness.Now - date).TotalSeconds));
            Assert.That(row.CopiesFrom, Is.EqualTo(date));
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationCategoryStarted>().Single().CopiesFrom, Is.EqualTo(date));
        }
    }

    [Test]
    public async Task Starting_a_category_stores_the_estimate_for_its_date_so_it_shows_a_total_before_the_copier_reaches_it()
    {
        using var harness = await Migrated();
        var date = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);
        harness.Estimates[MigrationCategoryIds.EventLog] = 4200;

        var response = await harness.Api.Start(MigrationCategoryIds.EventLog, date);
        var row = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row!.SourceTotal, Is.EqualTo(4200));
            Assert.That(harness.EstimateCalls, Is.EqualTo(new[] { (MigrationCategoryIds.EventLog, (DateTime?)date) }));
            Assert.That(Category(response.Status!, MigrationCategoryIds.EventLog).SourceTotal, Is.EqualTo(4200));
        }
    }

    [Test]
    public async Task Starting_a_category_stores_no_total_when_the_source_has_no_estimate()
    {
        using var harness = await Migrated();

        _ = await harness.Api.Start(MigrationCategoryIds.EventLog, null);

        Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.SourceTotal, Is.Null);
    }

    [Test]
    public async Task Reading_the_status_does_not_open_the_source_or_estimate()
    {
        using var harness = await Migrated();
        harness.Estimates[MigrationCategoryIds.EventLog] = 4200;
        await harness.Api.Start(MigrationCategoryIds.EventLog, null);
        harness.EstimateCalls.Clear();
        var opensAfterStart = harness.SourceOpens;

        _ = await harness.Api.GetStatus(includeErrors: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.EstimateCalls, Is.Empty);
            Assert.That(harness.SourceOpens, Is.EqualTo(opensAfterStart));
        }
    }

    [Test]
    public async Task Starting_a_category_without_a_window_copies_every_row()
    {
        using var harness = await Migrated();

        var response = await harness.Api.Start(MigrationCategoryIds.UnresolvedFailedMessages, null);
        var row = await harness.Store.Read(MigrationCategoryIds.UnresolvedFailedMessages);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(row!.StartedWindowSeconds, Is.Null);
            Assert.That(Category(response.Status!, MigrationCategoryIds.UnresolvedFailedMessages).CopyRange, Is.Null);
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationCategoryStarted>().Single().CopiesFrom, Is.Null);
        }
    }

    [Test]
    public async Task A_start_date_for_a_category_without_a_window_is_invalid()
    {
        using var harness = await Migrated();

        var response = await harness.Api.Start(MigrationCategoryIds.UnresolvedFailedMessages, EventLogEarliest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.InvalidCopiesFrom));
            Assert.That(response.Reason, Is.EqualTo("UnresolvedFailedMessages copies every row, so it takes no date."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
        }
    }

    [Test]
    public async Task A_start_date_without_a_utc_kind_or_out_of_range_is_invalid()
    {
        using var harness = await Migrated();

        var withoutKind = await harness.Api.Start(MigrationCategoryIds.EventLog, new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Unspecified));
        var tooEarly = await harness.Api.Start(MigrationCategoryIds.EventLog, EventLogEarliest.AddSeconds(-1));
        var tooLate = await harness.Api.Start(MigrationCategoryIds.EventLog, HostOpened.AddSeconds(1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new[] { withoutKind.Outcome, tooEarly.Outcome, tooLate.Outcome }, Is.All.EqualTo(Contracts.MigrationActionOutcome.InvalidCopiesFrom));
            Assert.That(withoutKind.Reason, Is.EqualTo(MigrationCopiesFromRules.NotUtcReason));
            Assert.That(tooEarly.Reason, Is.EqualTo("EventLog can copy from 2026-11-04T00:00:00Z at the earliest. Older rows are past its retention period, so SQL deletes them soon after they are copied."));
            Assert.That(tooLate.Reason, Is.EqualTo("EventLog can copy from 2026-11-18T07:00:00Z at the latest, when ServiceControl first opened on SQL. RavenDB holds no newer rows."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
        }
    }

    [Test]
    public async Task Starting_a_category_this_build_cannot_copy_is_refused_and_it_can_only_be_abandoned()
    {
        using var harness = await Migrated(sourceSupports: [.. MigrationCategoryRegistry.All.Select(category => category.Id).Where(id => id != MigrationCategoryIds.EventLog)]);

        var response = await harness.Api.Start(MigrationCategoryIds.EventLog, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo("This build cannot copy EventLog, so it cannot start."));
            Assert.That(Category(response.Status!, MigrationCategoryIds.EventLog).AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Abandon }));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
        }
    }

    [Test]
    public async Task An_action_on_a_required_category_is_refused()
    {
        using var harness = await Migrated();

        var response = await harness.Api.Abandon(MigrationCategoryIds.KnownEndpoints);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo("KnownEndpoints is copied before ServiceControl opens, so there is nothing to abandon from here."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
        }
    }

    [Test]
    public async Task Starting_while_another_category_copies_stops_the_run_first_and_wakes_the_copier_after()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress, new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc));
        var runToken = harness.Coordinator.BeginRun(CancellationToken.None);
        harness.Coordinator.Report(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, 0);

        var starting = harness.Api.Start(MigrationCategoryIds.EventLog, null);
        await MigrationApiHarness.WaitUntil(() => harness.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runToken.IsCancellationRequested, Is.True);
            Assert.That(starting.IsCompleted, Is.False, "the rows are the copier's while its engine runs");
            Assert.That(await harness.Store.Read(MigrationCategoryIds.EventLog), Is.Null);
        }

        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);
        harness.Coordinator.EngineStopped();
        var response = await starting.WaitAsync(Patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(await harness.Store.Read(MigrationCategoryIds.EventLog), Is.Not.Null);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Pausing_a_copying_category_saves_it_paused_and_leaves_the_others_copying()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        await harness.SeedStarted(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.InProgress);

        var response = await harness.Api.Pause(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Paused));
            Assert.That(response.Status!.Phase, Is.EqualTo(Contracts.MigrationPhase.Copying));
            var eventLog = Category(response.Status, MigrationCategoryIds.EventLog);
            Assert.That(eventLog.OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Paused));
            Assert.That(eventLog.AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Resume, Contracts.MigrationAction.Abandon }));
            var paused = harness.Events.RaisedEvents.OfType<MigrationCategoryPaused>().Single();
            Assert.That((paused.PausedAt, paused.CategoryId), Is.EqualTo((harness.Now, MigrationCategoryIds.EventLog)));
        }
    }

    [Test]
    public async Task Pausing_a_paused_category_is_refused()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.Paused, EventLogEarliest);

        var response = await harness.Api.Pause(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo("EventLog is Paused, so pause is not available."));
            Assert.That(harness.Events.RaisedEvents, Is.Empty);
        }
    }

    [Test]
    public async Task Resuming_a_paused_category_saves_it_copying_and_wakes_the_copier()
    {
        using var harness = await Migrated();
        var paused = await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.Paused, EventLogEarliest);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var response = await harness.Api.Resume(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(await harness.Store.Read(MigrationCategoryIds.EventLog), Is.EqualTo(paused with { State = MigrationCategoryState.InProgress, Version = paused.Version + 1 }), "the cursor and the date stay, so the copy carries on where it stopped");
            Assert.That(response.Status!.Phase, Is.EqualTo(Contracts.MigrationPhase.Copying));
            var resumed = harness.Events.RaisedEvents.OfType<MigrationCategoryResumed>().Single();
            Assert.That((resumed.ResumedAt, resumed.CategoryId), Is.EqualTo((harness.Now, MigrationCategoryIds.EventLog)));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Resuming_a_copying_category_after_the_copier_stopped_on_an_error_wakes_it_without_a_write()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest, SourceError);
        harness.Coordinator.EndRun(MigrationCopierRunState.Stopped, SourceError);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var before = await harness.Api.GetStatus(includeErrors: true);
        var response = await harness.Api.Resume(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Category(before, MigrationCategoryIds.EventLog).AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Pause, Contracts.MigrationAction.Resume, Contracts.MigrationAction.Abandon }),
                "ServicePulse offers the resume the route accepts");
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted), "an operator can try the source again from ServicePulse without a restart");
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationCategoryResumed>().Count(), Is.EqualTo(1));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Retrying_a_failed_category_reads_it_again_from_the_start_with_the_same_date()
    {
        using var harness = await Migrated();
        var date = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc);
        var failed = await harness.Store.Upsert(MigrationOperatorCommands.StartRow(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, harness.Now, date) with
        {
            State = MigrationCategoryState.Halted,
            Cursor = new MigrationDateCursor(date.AddDays(3), "FailedMessages/40").ToString(),
            CopiedCount = 40,
            SkippedCount = 200,
            LastError = "Halted: 200 of 240 rows skipped in this run exceeds the configured threshold of 5% and 100 rows."
        });
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var response = await harness.Api.Retry(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        var saved = await harness.Store.Read(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That((saved!.State, saved.Cursor, saved.CopiedCount, saved.SkippedCount, saved.LastError), Is.EqualTo((MigrationCategoryState.NotStarted, (string?)null, 0L, 0L, (string?)null)));
            Assert.That(saved.CopiesFrom, Is.EqualTo(date));
            Assert.That(saved.StartedAt, Is.EqualTo(failed.StartedAt));
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationCategoryRetried>().Single().CategoryId, Is.EqualTo(MigrationCategoryIds.ArchivedAndResolvedFailedMessages));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Retrying_a_failed_event_log_is_refused()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted, EventLogEarliest);

        var response = await harness.Api.Retry(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo("EventLog cannot be retried, because its copied rows cannot be told from live ones once ServiceControl has opened on SQL. Abandon it to keep what was copied."));
            Assert.That(Category(response.Status!, MigrationCategoryIds.EventLog).AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Abandon }));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
        }
    }

    [Test]
    public async Task Abandoning_a_copying_category_keeps_what_it_copied_and_raises_the_event()
    {
        using var harness = await Migrated();
        await harness.Store.Upsert(MigrationOperatorCommands.StartRow(MigrationCategoryIds.EventLog, harness.Now, EventLogEarliest) with { State = MigrationCategoryState.InProgress, CopiedCount = 1200, SkippedCount = 3 });

        var response = await harness.Api.Abandon(MigrationCategoryIds.EventLog);
        var saved = await harness.Store.Read(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That((saved!.State, saved.CopiedCount, saved.SettledAt), Is.EqualTo((MigrationCategoryState.Abandoned, 1200L, (DateTime?)harness.Now)));
            Assert.That(Category(response.Status!, MigrationCategoryIds.EventLog).AvailableActions, Is.Empty);
            var abandoned = harness.Events.RaisedEvents.OfType<MigrationCategoryAbandoned>().Single();
            Assert.That(abandoned.AbandonedCategoryIds, Is.EqualTo(new[] { MigrationCategoryIds.EventLog }));
            Assert.That((abandoned.CopiedCount, abandoned.SkippedCount), Is.EqualTo((1200L, 3L)));
        }
    }

    [Test]
    public async Task Abandoning_a_category_that_has_not_started_writes_an_abandoned_row_so_it_never_starts()
    {
        using var harness = await Migrated();

        var response = await harness.Api.Abandon(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Abandoned));
            Assert.That(Category(response.Status!, MigrationCategoryIds.EventLog).OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Abandoned));
        }
    }

    [Test]
    public async Task A_category_the_stopped_run_finished_is_judged_again_and_the_copier_is_woken()
    {
        using var harness = await Migrated();
        var row = await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var pausing = harness.Api.Pause(MigrationCategoryIds.EventLog);
        await MigrationApiHarness.WaitUntil(() => harness.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        await harness.Store.Upsert(row with { State = MigrationCategoryState.Complete, SettledAt = harness.Now });
        harness.Coordinator.EngineStopped();
        var response = await pausing.WaitAsync(Patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable), "the engine's last batch can finish the category while it stops");
            Assert.That(response.Reason, Is.EqualTo("EventLog is Done, so pause is not available."));
            Assert.That(harness.UpsertsByTheApi, Is.Zero);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_copy_that_does_not_stop_within_the_budget_is_refused_and_woken()
    {
        using var harness = await Migrated();
        var row = await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var pausing = harness.Api.Pause(MigrationCategoryIds.EventLog);
        await MigrationApiHarness.WaitUntil(() => harness.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        harness.Clock.Advance(MigrationApi.EngineStopBudget);
        var response = await pausing.WaitAsync(Patience);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.CopyStillStopping));
            Assert.That(response.Reason, Is.EqualTo("The background copy did not stop within 30 seconds, so nothing was changed. Try again."));
            Assert.That(await harness.Store.Read(MigrationCategoryIds.EventLog), Is.EqualTo(row));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_version_conflict_on_the_save_is_refused_and_wakes_the_copier()
    {
        using var harness = await Migrated();
        var row = await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        harness.BeforeUpsert = _ => throw new MigrationCheckpointConflictException("Checkpoint EventLog was saved by another writer.");
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var response = await harness.Api.Pause(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.CheckpointConflict));
            Assert.That(response.Reason, Is.EqualTo("Another writer saved the checkpoint of EventLog first, so nothing was changed. Only one ServiceControl main instance may run against this database."));
            Assert.That(await harness.Store.Read(MigrationCategoryIds.EventLog), Is.EqualTo(row));
            Assert.That(harness.Events.RaisedEvents, Is.Empty);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_client_that_disconnects_once_the_write_starts_still_gets_the_action()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        using var request = new CancellationTokenSource();
        harness.BeforeUpsert = _ =>
        {
            request.Cancel();
            return Task.CompletedTask;
        };

        var response = await harness.Api.Pause(MigrationCategoryIds.EventLog, request.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Paused));
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationCategoryPaused>().Count(), Is.EqualTo(1), "the pause took effect, so the activity feed shows it");
        }
    }

    [Test]
    public async Task An_action_waits_for_another_that_holds_the_rows()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        var held = await harness.Coordinator.Exclusive();

        var pausing = harness.Api.Pause(MigrationCategoryIds.EventLog);

        Assert.That(pausing.IsCompleted, Is.False, "the copier decides on the rows under the same gate, so an action cannot land between its read and its decision");

        held.Dispose();

        Assert.That((await pausing.WaitAsync(Patience)).Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
    }

    [Test]
    public async Task A_failed_event_raise_does_not_fail_the_action()
    {
        using var harness = await Migrated(domainEvents: new ThrowingDomainEvents());
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);

        var response = await harness.Api.Pause(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.Paused), "the row was saved before the event, so the pause took effect");
        }
    }

    [Test]
    public async Task Cancelling_records_the_marker_stops_the_run_and_wakes_the_loop()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        var runToken = harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var response = await harness.Api.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(response.Status!.Phase, Is.EqualTo(Contracts.MigrationPhase.Cancelling));
            Assert.That(response.Status.CancelRequestedAt, Is.EqualTo(harness.Now));
            Assert.That(response.Status.AvailableActions, Is.Empty);
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.EqualTo(harness.Now));
            Assert.That(runToken.IsCancellationRequested, Is.True);
            await waiting.WaitAsync(Patience);
            Assert.That(harness.Events.RaisedEvents, Is.Empty, "the copier raises MigrationCancelled once it has written the rows");
            Assert.That((await harness.Store.Read(MigrationCategoryIds.EventLog))!.State, Is.EqualTo(MigrationCategoryState.InProgress), "the copier, not the request, abandons the rows");
        }
    }

    [Test]
    public async Task Cancelling_with_nothing_outstanding_is_refused()
    {
        using var harness = await Migrated();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete, EventLogEarliest);

        var response = await harness.Api.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo("Every optional category is finished, so there is nothing to cancel."));
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.Null);
        }
    }

    [Test]
    public async Task Acknowledging_a_finished_copy_stores_the_marker_raises_the_event_and_reports_none()
    {
        using var harness = await Migrated();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete, EventLogEarliest);
        var before = await harness.Api.GetStatus(includeErrors: true);

        var response = await harness.Api.Acknowledge();
        var status = await harness.Api.GetStatus(includeErrors: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Phase, Is.EqualTo(Contracts.MigrationPhase.Finished));
            Assert.That(before.AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Acknowledge }));
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(response.Status!.Phase, Is.EqualTo(Contracts.MigrationPhase.None));
            Assert.That(response.Status.AvailableActions, Is.Empty);
            Assert.That(status.Phase, Is.EqualTo(Contracts.MigrationPhase.None));
            Assert.That(status.AvailableActions, Is.Empty);
            Assert.That(harness.Readiness.AcknowledgedMarker, Is.EqualTo(harness.Now));
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationAcknowledged>().Single().AcknowledgedAt, Is.EqualTo(harness.Now));
            Assert.That(await harness.Store.ReadAll(), Is.Not.Empty, "the rows stay, so verify and the instructions can still read what the copy did");
        }
    }

    [Test]
    public async Task Acknowledging_twice_is_refused_the_second_time_and_raises_one_event()
    {
        using var harness = await Migrated();
        await harness.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete, EventLogEarliest);
        await harness.Api.Acknowledge();
        harness.Clock.Advance(TimeSpan.FromMinutes(5));

        var second = await harness.Api.Acknowledge();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(harness.Readiness.AcknowledgedMarker, Is.EqualTo(MigrationApiHarness.Start), "the first stamp stands");
            Assert.That(harness.Events.RaisedEvents.OfType<MigrationAcknowledged>(), Has.Exactly(1).Items);
        }
    }

    [TestCase(MigrationCategoryState.InProgress, "The background copy is not finished, so there is nothing to acknowledge yet.")]
    [TestCase(MigrationCategoryState.Paused, "The background copy is not finished, so there is nothing to acknowledge yet.")]
    public async Task Acknowledging_a_copy_that_is_not_finished_is_refused(MigrationCategoryState state, string reason)
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, state, EventLogEarliest);

        var response = await harness.Api.Acknowledge();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo(reason));
            Assert.That(harness.Readiness.AcknowledgedMarker, Is.Null);
            Assert.That(harness.Events.RaisedEvents, Is.Empty);
        }
    }

    [Test]
    public async Task Acknowledging_with_no_rows_is_refused()
    {
        using var harness = new MigrationApiHarness();

        var response = await harness.Api.Acknowledge();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo("No finished data migration is waiting to be acknowledged."));
            Assert.That(harness.Readiness.AcknowledgedMarker, Is.Null);
        }
    }

    [Test]
    public async Task Cancelling_again_while_a_cancel_is_pending_is_refused()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        await harness.Readiness.RecordCancelRequested();

        var response = await harness.Api.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(response.Reason, Is.EqualTo("The background copy is already being cancelled."));
        }
    }

    [Test]
    public async Task A_cancel_whose_abandon_stopped_is_offered_again_and_keeps_the_first_stamp()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        await harness.Readiness.RecordCancelRequested();
        harness.Coordinator.EndRun(MigrationCopierRunState.Stopped, "Checkpoint EventLog was saved by another writer.");
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);

        var resume = await harness.Api.Resume(MigrationCategoryIds.EventLog);
        var cancel = await harness.Api.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resume.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.NotAvailable));
            Assert.That(resume.Reason, Is.EqualTo("The background copy is being cancelled, so there is nothing to resume."));
            Assert.That(resume.Status!.AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Cancel }), "a second cancel retries the abandon");
            Assert.That(cancel.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(harness.Readiness.CancelRequestedMarker, Is.EqualTo(MigrationApiHarness.Start));
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task A_client_that_disconnects_once_the_cancel_is_recorded_still_gets_the_cancel()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest);
        var runToken = harness.Coordinator.BeginRun(CancellationToken.None);
        var waiting = harness.Coordinator.WaitForResume(CancellationToken.None);
        using var request = new CancellationTokenSource();
        harness.AfterMarkerWrite = request.Cancel;

        var response = await harness.Api.Cancel(request.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Outcome, Is.EqualTo(Contracts.MigrationActionOutcome.Accepted));
            Assert.That(response.Status!.Phase, Is.EqualTo(Contracts.MigrationPhase.Cancelling));
            Assert.That(runToken.IsCancellationRequested, Is.True);
            await waiting.WaitAsync(Patience);
        }
    }

    [Test]
    public async Task Error_text_is_hidden_from_a_reader()
    {
        using var harness = await Migrated();
        await harness.SeedStarted(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, EventLogEarliest, SourceError);
        harness.Coordinator.EndRun(MigrationCopierRunState.Stopped, SourceError);

        var reader = await harness.Api.GetStatus(includeErrors: false);
        var manager = await harness.Api.GetStatus(includeErrors: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.Copier.HasError, Is.True);
            Assert.That(reader.Copier.LastError, Is.Null);
            Assert.That(Category(reader, MigrationCategoryIds.EventLog).HasError, Is.True);
            Assert.That(Category(reader, MigrationCategoryIds.EventLog).LastError, Is.Null);
            Assert.That(manager.Copier.LastError, Is.EqualTo(SourceError));
            Assert.That(Category(manager, MigrationCategoryIds.EventLog).LastError, Is.EqualTo(SourceError));
        }
    }

    static async Task<MigrationApiHarness> Migrated(IReadOnlyCollection<string>? sourceSupports = null, IDomainEvents? domainEvents = null)
    {
        var harness = new MigrationApiHarness(sourceSupports: sourceSupports, domainEvents: domainEvents);
        harness.Readiness.HostOpenedMarker = HostOpened;
        await harness.SeedRequiredDone();
        return harness;
    }

    static Contracts.MigrationCategoryStatus Category(Contracts.MigrationStatus status, string categoryId) =>
        status.Categories.Single(category => category.CategoryId == categoryId);

    sealed class ThrowingDomainEvents : IDomainEvents
    {
        public Task Raise<T>(T domainEvent, CancellationToken cancellationToken = default) where T : IDomainEvent =>
            throw new InvalidOperationException("The event log is unavailable.");
    }
}
