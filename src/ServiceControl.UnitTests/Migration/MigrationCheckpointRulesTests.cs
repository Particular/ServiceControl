#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Globalization;
using System.Linq;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationCheckpointRulesTests
{
    static readonly DateTime StartedTwoDaysAgo = new(2026, 9, 9, 10, 0, 0, DateTimeKind.Utc);

    static MigrationCheckpoint Checkpoint(string categoryId, MigrationCategoryState state, DateTime? startedAt = null, string? lastError = null) =>
        new(
            CategoryId: categoryId,
            State: state,
            Cursor: null,
            CopiedCount: 0,
            SkippedCount: 0,
            SourceTotal: null,
            SkipReasons: null,
            StartedAt: startedAt,
            LastProgressAt: null,
            SettledAt: null,
            LastError: lastError);

    [Test]
    public void CopiesFrom_is_the_start_minus_the_window() =>
        Assert.That((Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress, startedAt: StartedTwoDaysAgo) with { StartedWindowSeconds = 3600 }).CopiesFrom, Is.EqualTo(StartedTwoDaysAgo.AddHours(-1)));

    [Test]
    public void CopiesFrom_is_null_when_there_is_no_window() =>
        Assert.That(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.InProgress, startedAt: StartedTwoDaysAgo).CopiesFrom, Is.Null);

    [Test]
    public void CopiesFrom_throws_naming_the_category_when_there_is_a_window_but_no_start()
    {
        var checkpoint = Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted) with { StartedWindowSeconds = 3600 };

        var failure = Assert.Throws<InvalidOperationException>(() => _ = checkpoint.CopiesFrom);

        Assert.That(failure!.Message, Does.Contain(MigrationCategoryIds.ArchivedAndResolvedFailedMessages));
    }

    [TestCase(MigrationCategoryState.Complete)]
    [TestCase(MigrationCategoryState.Abandoned)]
    public void A_finished_category_is_not_outstanding(MigrationCategoryState state) =>
        Assert.That(Checkpoint(MigrationCategoryIds.KnownEndpoints, state).IsOutstanding(MigrationCategoryKind.Required, selected: true), Is.False);

    [TestCase(MigrationCategoryState.Halted)]
    [TestCase(MigrationCategoryState.CompleteWithErrors)]
    public void A_failed_category_is_outstanding(MigrationCategoryState state) =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, state, startedAt: StartedTwoDaysAgo).IsOutstanding(MigrationCategoryKind.Optional, selected: true), Is.True,
            "a Failed category waits for the operator, so it is not finished");

    [Test]
    public void An_optional_category_turned_off_before_it_started_is_not_outstanding() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted, lastError: "RavenDB unreachable").IsOutstanding(MigrationCategoryKind.Optional, selected: false), Is.False,
            "a window of 0 turns an optional category off until it starts, so its never-started row is not work left to do");

    [Test]
    public void An_optional_category_in_progress_is_outstanding_with_its_window_at_zero() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress).IsOutstanding(MigrationCategoryKind.Optional, selected: false), Is.True,
            "only a NotStarted row can be turned off by a window of 0, so a row in any other unfinished state is still work left to do");

    [Test]
    public void An_optional_category_selected_before_it_started_is_outstanding() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted).IsOutstanding(MigrationCategoryKind.Optional, selected: true), Is.True,
            "a window above 0 selects the category, so its never-started row is work the copy still has to do");

    [Test]
    public void An_optional_category_that_has_started_is_outstanding_with_its_window_at_zero() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted, startedAt: StartedTwoDaysAgo).IsOutstanding(MigrationCategoryKind.Optional, selected: false), Is.True,
            "a retried row keeps StartedAt, and what it copied before is in the target, so only abandoning ends it");

    [Test]
    public void A_required_category_that_never_started_is_outstanding_whatever_the_selection() =>
        Assert.That(Checkpoint(MigrationCategoryIds.EndpointSettings, MigrationCategoryState.NotStarted).IsOutstanding(MigrationCategoryKind.Required, selected: false), Is.True,
            "the windows select optional categories only, and a run seeds a NotStarted row for every required category before copying the first");

    [Test]
    public void A_category_with_no_row_cannot_be_retried() =>
        Assert.That(((MigrationCheckpoint?)null).CanBeRetried(), Is.False,
            "with no row there is nothing to reset, so status must not offer a retry");

    static readonly DateTime Marker = new(2026, 11, 19, 10, 0, 0, DateTimeKind.Utc);
    static readonly string[] OptionalIds = [MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments, MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages];
    static readonly string[] NothingCopyable = [];

    [TestCase(MigrationCategoryState.NotStarted, MigrationOperatorState.Copying)]
    [TestCase(MigrationCategoryState.InProgress, MigrationOperatorState.Copying)]
    [TestCase(MigrationCategoryState.Blocked, MigrationOperatorState.Copying)]
    [TestCase(MigrationCategoryState.Paused, MigrationOperatorState.Paused)]
    [TestCase(MigrationCategoryState.Complete, MigrationOperatorState.Done)]
    [TestCase(MigrationCategoryState.Halted, MigrationOperatorState.Failed)]
    [TestCase(MigrationCategoryState.CompleteWithErrors, MigrationOperatorState.Failed)]
    [TestCase(MigrationCategoryState.Abandoned, MigrationOperatorState.Abandoned)]
    public void Every_stored_state_folds_into_one_operator_state(MigrationCategoryState stored, MigrationOperatorState shown) =>
        Assert.That(MigrationCheckpointRules.OperatorState(stored), Is.EqualTo(shown));

    [Test]
    public void A_category_with_no_row_is_not_started() =>
        Assert.That(MigrationCheckpointRules.OperatorState(null), Is.EqualTo(MigrationOperatorState.NotStarted));

    [Test]
    public void Outstanding_optional_rows_come_in_registry_order_without_required_or_unknown_rows()
    {
        MigrationCheckpoint[] rows =
        [
            Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Paused),
            Row(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.InProgress),
            Row("SomeCategoryFromANewerBuild", MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete)
        ];

        Assert.That(MigrationCheckpointRules.OutstandingOptional(rows).Select(row => row.CategoryId),
            Is.EqualTo(new[] { MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages }),
            "a required row and a row under an unknown id hold the host closed instead, and the abandon writes in registry order");
    }

    [Test]
    public void The_optional_categories_without_a_row_are_not_started_in_registry_order()
    {
        MigrationCheckpoint[] rows =
        [
            Row(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Abandoned)
        ];

        Assert.That(MigrationCheckpointRules.NotStartedOptional(rows).Select(category => category.Id),
            Is.EqualTo(new[] { MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages }));
    }

    [Test]
    public void No_rows_is_none_with_nothing_to_do()
    {
        var phase = MigrationCheckpointRules.Phase([], Marker, OptionalIds);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(phase, Is.EqualTo(MigrationCopyPhase.None), "a database no migration has touched has no phase, whatever stale marker it holds");
            Assert.That(MigrationCheckpointRules.AvailableActions(phase, copierStopped: false), Is.Empty);
        }
    }

    [Test]
    public void A_finished_copy_that_was_acknowledged_has_no_phase_and_no_action()
    {
        var phase = MigrationCheckpointRules.Phase([.. OptionalIds.Select(id => Row(id, MigrationCategoryState.Complete))], null, OptionalIds, acknowledgedAt: Marker);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(phase, Is.EqualTo(MigrationCopyPhase.None));
            Assert.That(MigrationCheckpointRules.AvailableActions(phase, copierStopped: false), Is.Empty);
        }
    }

    [Test]
    public void An_acknowledgement_does_not_hide_a_copy_that_is_not_finished()
    {
        MigrationCheckpoint[] rows = [.. OptionalIds.Select(id => Row(id, MigrationCategoryState.Complete)).SkipLast(1), Row(OptionalIds[^1], MigrationCategoryState.InProgress)];

        Assert.That(MigrationCheckpointRules.Phase(rows, null, OptionalIds, acknowledgedAt: Marker), Is.EqualTo(MigrationCopyPhase.Copying));
    }

    [Test]
    public void Finished_required_rows_with_no_optional_row_wait_for_the_optional_categories_to_start()
    {
        MigrationCheckpoint[] rows =
        [
            Row(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete),
            Row(MigrationCategoryIds.EndpointSettings, MigrationCategoryState.Abandoned)
        ];

        var phase = MigrationCheckpointRules.Phase(rows, null, OptionalIds);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(phase, Is.EqualTo(MigrationCopyPhase.NotStarted), "ServicePulse starts or abandons each optional category, so the copy is not finished before it has");
            Assert.That(MigrationCheckpointRules.AvailableActions(phase, copierStopped: false), Is.EqualTo(new[] { MigrationCopyAction.Cancel }));
        }
    }

    [Test]
    public void Every_optional_category_finished_is_finished_even_under_a_stale_cancel_marker()
    {
        var phase = MigrationCheckpointRules.Phase([.. OptionalIds.Select(id => Row(id, MigrationCategoryState.Abandoned))], Marker, OptionalIds);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(phase, Is.EqualTo(MigrationCopyPhase.Finished), "a marker left behind must not make a finished migration read as cancelling for ever");
            Assert.That(MigrationCheckpointRules.AvailableActions(phase, copierStopped: false), Is.EqualTo(new[] { MigrationCopyAction.Acknowledge }));
        }
    }

    [Test]
    public void An_unfinished_row_under_an_unknown_id_counts_as_required_and_holds_nothing_here()
    {
        MigrationCheckpoint[] rows = [Row("SomeCategoryFromANewerBuild", MigrationCategoryState.InProgress), .. OptionalIds.Select(id => Row(id, MigrationCategoryState.Complete))];

        Assert.That(MigrationCheckpointRules.Phase(rows, null, OptionalIds), Is.EqualTo(MigrationCopyPhase.Finished),
            "the startup gate keeps the host closed on that row, so the background copy has nothing to say about it");
    }

    [Test]
    public void A_cancel_request_outranks_every_other_phase()
    {
        MigrationCheckpoint[] rows = [Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress), Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Paused)];

        var phase = MigrationCheckpointRules.Phase(rows, Marker, OptionalIds);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(phase, Is.EqualTo(MigrationCopyPhase.Cancelling));
            Assert.That(MigrationCheckpointRules.AvailableActions(phase, copierStopped: false), Is.Empty, "a cancel cannot be undone, so nothing is offered while the loop performs it");
        }
    }

    [Test]
    public void A_copyable_row_still_copying_is_copying() =>
        Assert.That(MigrationCheckpointRules.Phase([Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress)], null, OptionalIds), Is.EqualTo(MigrationCopyPhase.Copying));

    [Test]
    public void A_copyable_row_beside_a_failed_and_a_paused_one_is_still_copying()
    {
        MigrationCheckpoint[] rows =
        [
            Row(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.Paused),
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted),
            Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress)
        ];

        Assert.That(MigrationCheckpointRules.Phase(rows, null, OptionalIds), Is.EqualTo(MigrationCopyPhase.Copying),
            "a Failed or Paused category does not stop the others, so the copy is still running");
    }

    [TestCase(MigrationCategoryState.Halted, MigrationCopyPhase.Failed)]
    [TestCase(MigrationCategoryState.CompleteWithErrors, MigrationCopyPhase.Failed)]
    [TestCase(MigrationCategoryState.Paused, MigrationCopyPhase.Paused)]
    public void A_blocked_row_takes_the_phase_of_the_category_it_waits_for(MigrationCategoryState predecessorState, MigrationCopyPhase expected)
    {
        MigrationCheckpoint[] rows = [Row(MigrationCategoryIds.UnresolvedFailedMessages, predecessorState), Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Blocked)];

        Assert.That(MigrationCheckpointRules.Phase(rows, null, OptionalIds), Is.EqualTo(expected), "nothing copies while the category the blocked one must follow is stopped");
    }

    [Test]
    public void A_failed_row_outranks_a_paused_one()
    {
        MigrationCheckpoint[] rows = [Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted), Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Paused)];

        Assert.That(MigrationCheckpointRules.Phase(rows, null, OptionalIds), Is.EqualTo(MigrationCopyPhase.Failed), "the Failed category waits for the operator, the Paused one only for a resume");
    }

    [Test]
    public void A_failed_row_beside_one_this_build_cannot_copy_is_failed()
    {
        MigrationCheckpoint[] rows = [Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted), Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted)];

        Assert.That(MigrationCheckpointRules.Phase(rows, null, [MigrationCategoryIds.EventLog]), Is.EqualTo(MigrationCopyPhase.Failed), "the operator can act on the Failed one, and nothing can act on the other");
    }

    [Test]
    public void Paused_rows_with_nothing_else_copying_are_paused() =>
        Assert.That(MigrationCheckpointRules.Phase([Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Paused)], null, OptionalIds), Is.EqualTo(MigrationCopyPhase.Paused));

    [Test]
    public void A_started_row_this_build_cannot_copy_is_waiting() =>
        Assert.That(MigrationCheckpointRules.Phase([Row(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted)], null, NothingCopyable), Is.EqualTo(MigrationCopyPhase.Waiting),
            "nothing runs, and the operator can only abandon or cancel it");

    [TestCase(MigrationCopyPhase.None, false, new MigrationCopyAction[0])]
    [TestCase(MigrationCopyPhase.Finished, false, new[] { MigrationCopyAction.Acknowledge })]
    [TestCase(MigrationCopyPhase.Cancelling, false, new MigrationCopyAction[0])]
    [TestCase(MigrationCopyPhase.Cancelling, true, new[] { MigrationCopyAction.Cancel }, TestName = "A cancel whose abandon stopped on an error is offered again")]
    [TestCase(MigrationCopyPhase.NotStarted, false, new[] { MigrationCopyAction.Cancel })]
    [TestCase(MigrationCopyPhase.Waiting, false, new[] { MigrationCopyAction.Cancel })]
    [TestCase(MigrationCopyPhase.Copying, false, new[] { MigrationCopyAction.Cancel })]
    [TestCase(MigrationCopyPhase.Paused, false, new[] { MigrationCopyAction.Cancel })]
    [TestCase(MigrationCopyPhase.Failed, true, new[] { MigrationCopyAction.Cancel })]
    public void The_whole_copy_offers_cancel_while_anything_is_left(MigrationCopyPhase phase, bool copierStopped, MigrationCopyAction[] actions) =>
        Assert.That(MigrationCheckpointRules.AvailableActions(phase, copierStopped), Is.EqualTo(actions));

    [Test]
    public void A_required_category_takes_no_action() =>
        Assert.That(MigrationCheckpointRules.CategoryActions(Category(MigrationCategoryIds.KnownEndpoints), Row(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Halted), MigrationCopyPhase.Copying, copyable: true, copierStopped: false), Is.Empty,
            "the host opens only once every required category is finished, so the guided run is where they are retried or abandoned");

    [TestCase(MigrationCopyPhase.Cancelling)]
    [TestCase(MigrationCopyPhase.None)]
    public void No_category_takes_an_action_while_a_cancel_is_pending_or_before_any_migration(MigrationCopyPhase phase) =>
        Assert.That(MigrationCheckpointRules.CategoryActions(Category(MigrationCategoryIds.EventLog), null, phase, copyable: true, copierStopped: false), Is.Empty);

    [TestCase(true, new[] { MigrationCopyAction.Start, MigrationCopyAction.Abandon })]
    [TestCase(false, new[] { MigrationCopyAction.Abandon })]
    public void A_category_with_no_row_starts_only_when_this_build_can_copy_it(bool copyable, MigrationCopyAction[] actions) =>
        Assert.That(MigrationCheckpointRules.CategoryActions(Category(MigrationCategoryIds.EventLog), null, MigrationCopyPhase.NotStarted, copyable, copierStopped: false), Is.EqualTo(actions));

    [TestCase(MigrationCategoryState.InProgress, false, null, new[] { MigrationCopyAction.Pause, MigrationCopyAction.Abandon })]
    [TestCase(MigrationCategoryState.InProgress, true, null, new[] { MigrationCopyAction.Pause, MigrationCopyAction.Abandon }, TestName = "A stopped copier adds no resume to a row without an error")]
    [TestCase(MigrationCategoryState.InProgress, true, "RavenDB is unreachable", new[] { MigrationCopyAction.Pause, MigrationCopyAction.Resume, MigrationCopyAction.Abandon }, TestName = "A row the stopped copier failed on can be resumed")]
    [TestCase(MigrationCategoryState.Paused, false, null, new[] { MigrationCopyAction.Resume, MigrationCopyAction.Abandon })]
    [TestCase(MigrationCategoryState.Halted, false, "Halted", new[] { MigrationCopyAction.Retry, MigrationCopyAction.Abandon })]
    [TestCase(MigrationCategoryState.Complete, false, null, new MigrationCopyAction[0])]
    [TestCase(MigrationCategoryState.Abandoned, false, null, new MigrationCopyAction[0])]
    public void A_started_category_takes_the_actions_of_its_state(MigrationCategoryState state, bool copierStopped, string? lastError, MigrationCopyAction[] actions)
    {
        var row = Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, state) with { LastError = lastError };

        Assert.That(MigrationCheckpointRules.CategoryActions(Category(row.CategoryId), row, MigrationCopyPhase.Copying, copyable: true, copierStopped), Is.EqualTo(actions));
    }

    [Test]
    public void A_failed_event_log_can_only_be_abandoned() =>
        Assert.That(MigrationCheckpointRules.CategoryActions(Category(MigrationCategoryIds.EventLog), Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted), MigrationCopyPhase.Failed, copyable: true, copierStopped: false),
            Is.EqualTo(new[] { MigrationCopyAction.Abandon }), "SQL renumbers event log items, so a retry could neither delete what the first copy wrote nor read it again without duplicating it");

    [TestCase(MigrationCategoryIds.EventLog, false)]
    [TestCase(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, true)]
    public void Only_the_event_log_cannot_be_retried_once_the_host_has_opened(string categoryId, bool retryable) =>
        Assert.That(MigrationCheckpointRules.CanBeRetriedOnceOpen(categoryId), Is.EqualTo(retryable));

    [Test]
    public void A_window_without_a_start_has_no_copies_from_date_rather_than_throwing() =>
        Assert.That(MigrationCheckpointRules.CopiesFromOf(Row(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted) with { StartedWindowSeconds = 3600 }), Is.Null);

    [TestCase(null, "2026-11-10T00:00:00.0000000Z EventLogItems/1", MigrationCategoryState.InProgress, false, TestName = "No CopiesFrom is never exhausted")]
    [TestCase("2026-11-12T00:00:00Z", "EventLogItems/1", MigrationCategoryState.InProgress, false, TestName = "A document id cursor is never exhausted")]
    [TestCase("2026-11-12T00:00:00Z", "2026-11-12T00:00:00.0000000Z EventLogItems/1", MigrationCategoryState.InProgress, false, TestName = "A cursor on CopiesFrom still has rows on that instant")]
    [TestCase("2026-11-12T00:00:00Z", "2026-11-11T23:59:59.9999999Z EventLogItems/1", MigrationCategoryState.InProgress, true, TestName = "A cursor older than CopiesFrom is exhausted")]
    [TestCase("2026-11-12T00:00:00Z", "2026-11-11T00:00:00.0000000Z EventLogItems/1", MigrationCategoryState.Paused, false, TestName = "A paused row is not exhausted")]
    public void The_range_is_exhausted_only_when_a_date_cursor_is_older_than_CopiesFrom(string? copiesFrom, string? cursor, MigrationCategoryState state, bool exhausted)
    {
        var row = Row(MigrationCategoryIds.EventLog, state) with
        {
            Cursor = cursor,
            StartedAt = Marker,
            StartedWindowSeconds = copiesFrom is null ? null : (Marker.Ticks - DateTime.Parse(copiesFrom, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).Ticks) / TimeSpan.TicksPerSecond
        };

        Assert.That(MigrationCheckpointRules.RangeIsExhausted(row), Is.EqualTo(exhausted));
    }

    static MigrationCategory Category(string categoryId) => MigrationCategoryRegistry.Find(categoryId)!;

    static MigrationCheckpoint Row(string categoryId, MigrationCategoryState state) =>
        new(categoryId, state, null, 0, 0, null, null, null, null, null, null);
}
