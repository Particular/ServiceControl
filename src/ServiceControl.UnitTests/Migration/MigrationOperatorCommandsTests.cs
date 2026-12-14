#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using ServiceControl.Migration;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;

[TestFixture]
class MigrationOperatorCommandsTests
{
    static readonly DateTime StartedTwoDaysAgo = new(2026, 9, 9, 10, 0, 0, DateTimeKind.Utc);
    static readonly DateTime AbandonedAt = new(2026, 9, 11, 9, 30, 0, DateTimeKind.Utc);
    static readonly DateTime AbandonedLater = new(2026, 9, 11, 10, 0, 0, DateTimeKind.Utc);

    [TestCase(MigrationCategoryState.CompleteWithErrors, 3L, MigrationSkipReason.BodyUnreadable)]
    public void A_failed_category_is_read_again_from_the_start(MigrationCategoryState state, long skipped, MigrationSkipReason? reason)
    {
        var failed = Checkpoint("RecentAndRetriedFailedMessages", state, cursor: "cursor-9", copied: 997, skipped: skipped, lastError: "TimeoutException at cursor cursor-9: timed out",
            skipReasons: reason is null ? null : new Dictionary<MigrationSkipReason, long> { [reason.Value] = skipped },
            startedAt: StartedTwoDaysAgo, version: 7);

        var retried = MigrationOperatorCommands.Retry(failed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(retried.State, Is.EqualTo(MigrationCategoryState.NotStarted));
            Assert.That(retried.Cursor, Is.Null, "a retry never reuses the cursor, so an expired or unreadable one cannot fail the category again");
            Assert.That((retried.CopiedCount, retried.SkippedCount, retried.AlreadyPresentCount), Is.EqualTo((0L, 0L, 0L)), "a re-read counts again from nothing, or the fault skips it already fixed would keep the category Failed");
            Assert.That(retried.SkipReasons, Is.Null);
            Assert.That(retried.StartedAt, Is.EqualTo(StartedTwoDaysAgo), "--migration-status still shows when the category first started");
            Assert.That((retried.LastError, retried.SettledAt), Is.EqualTo(((string?)null, (DateTime?)null)));
            Assert.That(retried.Version, Is.EqualTo(failed.Version), "the reset is saved against the version that was read, so a race fails loudly");
        }
    }

    [TestCase("KnownEndpoints", MigrationCategoryState.NotStarted, null, 0L, "TimeoutException at cursor FailedMessages/40: RavenDB stopped answering")]
    [TestCase("KnownEndpoints", MigrationCategoryState.InProgress, "cursor-9", 40L, "TimeoutException at cursor cursor-9: timed out")]
    [TestCase("KnownEndpoints", MigrationCategoryState.Blocked, null, 0L, null)]
    [TestCase("KnownEndpoints", MigrationCategoryState.Complete, null, 0L, null)]
    [TestCase("KnownEndpoints", MigrationCategoryState.Abandoned, null, 0L, null)]
    public void Only_a_failed_category_can_be_retried(string categoryId, MigrationCategoryState state, string? cursor, long copied, string? lastError) =>
        Assert.That(() => MigrationOperatorCommands.Retry(Checkpoint(categoryId, state, cursor: cursor, copied: copied, lastError: lastError)),
            Throws.InvalidOperationException.With.Message.Contain("only a Failed category can be retried"),
            "an error alone does not make a category Failed, and the next run resumes any category that is not Failed");

    [Test]
    public async Task A_retry_racing_a_running_copy_fails_and_changes_nothing()
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(Checkpoint("KnownEndpoints", MigrationCategoryState.Halted, cursor: "cursor-9", copied: 40, lastError: "timed out"));
        var racing = new RacingCheckpointStore(store);

        Assert.ThrowsAsync<MigrationCheckpointConflictException>(() => MigrationOperatorCommands.ApplyRetry(racing, new InMemoryMigrationTarget(racing), "KnownEndpoints"));

        Assert.That((await store.Read("KnownEndpoints"))!.State, Is.EqualTo(MigrationCategoryState.Halted), "the copy's own write stands");
    }

    [Test]
    public void Abandoning_keeps_the_counts_and_the_reason()
    {
        var counted = Checkpoint("RecentAndRetriedFailedMessages", MigrationCategoryState.CompleteWithErrors, cursor: "cursor-9", copied: 997, skipped: 3, lastError: "3 rows were skipped as faults",
            skipReasons: new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.BodyUnreadable] = 3 },
            startedAt: WalkStartedAt, version: 7);
        var failed = counted with { StartedWindowSeconds = WindowBackTo(Day(4)) };

        var abandoned = MigrationOperatorCommands.Abandon(failed, Now);

        Assert.That(abandoned, Is.EqualTo(failed with { State = MigrationCategoryState.Abandoned, SettledAt = Now }),
            "the cursor, counts, reasons and error are the size of the loss and why it happened, and the window is how far back the copy reached, so an abandon keeps them");
    }

    [TestCase(MigrationCategoryState.Complete, "Done")]
    [TestCase(MigrationCategoryState.Abandoned, "Abandoned")]
    public async Task A_finished_category_cannot_be_abandoned_and_abandons_no_dependant(MigrationCategoryState state, string word)
    {
        var store = new InMemoryMigrationCheckpointStore();
        var finished = await store.Upsert(Checkpoint("KnownEndpoints", state, copied: 40, startedAt: StartedTwoDaysAgo));
        var settings = await store.Upsert(Checkpoint("EndpointSettings", MigrationCategoryState.Halted, cursor: "cursor-9", copied: 40, lastError: "timed out"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => MigrationOperatorCommands.ApplyAbandon(store, "KnownEndpoints", AbandonedAt, NullLogger.Instance),
                Throws.InvalidOperationException.With.Message.Contain($"KnownEndpoints is {word} and cannot be abandoned."));
            Assert.That(await store.Read("EndpointSettings"), Is.EqualTo(settings), "a refused abandon gives up nothing, so endpoint settings can still be retried");
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Abandoning_a_category_abandons_every_category_that_needs_its_data(bool dependantHasRow)
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(Checkpoint("KnownEndpoints", MigrationCategoryState.Halted, cursor: "cursor-9", copied: 40, lastError: "timed out"));
        if (dependantHasRow)
        {
            await store.Upsert(Checkpoint("EndpointSettings", MigrationCategoryState.Blocked));
        }

        var abandoned = await MigrationOperatorCommands.ApplyAbandon(store, "KnownEndpoints", AbandonedAt, NullLogger.Instance);

        var settings = (await store.Read("EndpointSettings"))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(abandoned.Select(row => row.CategoryId), Is.EqualTo(new[] { "EndpointSettings", "KnownEndpoints" }),
                "without a row, the next copy would seed endpoint settings and copy them against known endpoints that were never copied");
            Assert.That((settings.State, settings.SettledAt, settings.Cursor), Is.EqualTo((MigrationCategoryState.Abandoned, (DateTime?)AbandonedAt, (string?)null)),
                "settings copied for endpoints that were never copied would be deleted by the heartbeat settings sync");
            Assert.That((settings.CopiedCount, settings.SkippedCount, settings.AlreadyPresentCount), Is.EqualTo((0L, 0L, 0L)));
            Assert.That(await StateAndSettledAt(store, "KnownEndpoints"), Is.EqualTo((MigrationCategoryState.Abandoned, (DateTime?)AbandonedAt)));
        }
    }

    [Test]
    public async Task A_cascade_stopped_part_way_is_finished_by_running_the_command_again()
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(Checkpoint("KnownEndpoints", MigrationCategoryState.Halted, cursor: "cursor-9", copied: 40, lastError: "timed out"));
        await store.Upsert(Checkpoint("EndpointSettings", MigrationCategoryState.Blocked));

        Assert.ThrowsAsync<TimeoutException>(() => MigrationOperatorCommands.ApplyAbandon(new FailingOnThirdUpsertCheckpointStore(store), "KnownEndpoints", AbandonedAt, NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await store.Read("EndpointSettings"))!.State, Is.EqualTo(MigrationCategoryState.Abandoned));
            Assert.That((await store.Read("KnownEndpoints"))!.State, Is.EqualTo(MigrationCategoryState.Halted), "the named category is saved last, so a stopped command can be run again");
        }

        var abandoned = await MigrationOperatorCommands.ApplyAbandon(store, "KnownEndpoints", AbandonedLater, NullLogger.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(abandoned.Select(row => row.CategoryId), Is.EqualTo(new[] { "KnownEndpoints" }));
            Assert.That(await StateAndSettledAt(store, "KnownEndpoints"), Is.EqualTo((MigrationCategoryState.Abandoned, (DateTime?)AbandonedLater)));
            Assert.That((await store.Read("EndpointSettings"))!.SettledAt, Is.EqualTo(AbandonedAt), "an Abandoned dependant is final, so the second run leaves it alone");
        }
    }

    [Test]
    public async Task An_abandon_racing_a_copy_of_the_named_category_abandons_no_dependant()
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(Checkpoint("KnownEndpoints", MigrationCategoryState.InProgress, cursor: "cursor-9", copied: 40));
        var settings = await store.Upsert(Checkpoint("EndpointSettings", MigrationCategoryState.Blocked));

        Assert.ThrowsAsync<MigrationCheckpointConflictException>(() => MigrationOperatorCommands.ApplyAbandon(new RacingCheckpointStore(store), "KnownEndpoints", AbandonedAt, NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await store.Read("EndpointSettings"), Is.EqualTo(settings), "a copy still running on known endpoints would finish them under abandoned settings");
            Assert.That((await store.Read("KnownEndpoints"))!.State, Is.EqualTo(MigrationCategoryState.InProgress));
        }
    }

    static async Task<(MigrationCategoryState, DateTime?)> StateAndSettledAt(IMigrationCheckpointStore store, string categoryId)
    {
        var checkpoint = (await store.Read(categoryId))!;
        return (checkpoint.State, checkpoint.SettledAt);
    }

    static MigrationCheckpoint Checkpoint(
        string categoryId,
        MigrationCategoryState state,
        string? cursor = null,
        long copied = 0,
        long skipped = 0,
        string? lastError = null,
        IReadOnlyDictionary<MigrationSkipReason, long>? skipReasons = null,
        DateTime? startedAt = null,
        long version = 0) =>
        new(
            CategoryId: categoryId,
            State: state,
            Cursor: cursor,
            CopiedCount: copied,
            SkippedCount: skipped,
            SourceTotal: null,
            SkipReasons: skipReasons,
            StartedAt: startedAt,
            LastProgressAt: null,
            SettledAt: null,
            LastError: lastError,
            AlreadyPresentCount: 0,
            Version: version);

    // Its first Read saves the row once more before handing it back, which is what a copy committing a batch between the command's read and its write looks like.
    sealed class RacingCheckpointStore(IMigrationCheckpointStore inner) : IMigrationCheckpointStore
    {
        bool raced;

        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => inner.ReadAll(cancellationToken);

        public async Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default)
        {
            var stored = await inner.Read(categoryId, cancellationToken);

            if (!raced && stored is not null)
            {
                raced = true;
                await inner.Upsert(stored, cancellationToken);
            }

            return stored;
        }

        public Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default) => inner.Upsert(checkpoint, cancellationToken);
    }

    sealed class FailingOnThirdUpsertCheckpointStore(IMigrationCheckpointStore inner) : IMigrationCheckpointStore
    {
        int upserts;

        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => inner.ReadAll(cancellationToken);

        public Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default) => inner.Read(categoryId, cancellationToken);

        public Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default) =>
            ++upserts == 3 ? throw new TimeoutException("The database did not answer.") : inner.Upsert(checkpoint, cancellationToken);
    }

    [Test]
    public void A_start_writes_a_not_started_row_stamped_now_whose_window_reaches_back_to_the_date()
    {
        var now = Day(19).AddHours(9).AddTicks(1234567);

        var row = MigrationOperatorCommands.StartRow(MigrationCategoryIds.EventLog, now, Day(4));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.CategoryId, Is.EqualTo(MigrationCategoryIds.EventLog));
            Assert.That(row.State, Is.EqualTo(MigrationCategoryState.NotStarted));
            Assert.That(row.StartedAt, Is.EqualTo(Day(19).AddHours(9)), "both SQL providers read back whole seconds exactly");
            Assert.That(row.CopiesFrom, Is.EqualTo(Day(4)));
            Assert.That(row.Cursor, Is.Null);
            Assert.That(row.Version, Is.Zero, "a new row is inserted, so another writer that inserted it first conflicts");
        }
    }

    [Test]
    public void A_pause_keeps_everything_but_the_state()
    {
        var row = Walked(MigrationCategoryState.InProgress, cursorAt: Day(10), copiesFrom: Day(8));

        Assert.That(MigrationOperatorCommands.PauseRow(row), Is.EqualTo(row with { State = MigrationCategoryState.Paused }), "a resume carries on from the cursor");
    }

    [TestCase(MigrationCategoryState.Paused, MigrationCategoryState.InProgress)]
    [TestCase(MigrationCategoryState.InProgress, MigrationCategoryState.InProgress)]
    public void A_resume_copies_a_paused_row_again_and_leaves_a_copying_row_as_it_is(MigrationCategoryState before, MigrationCategoryState after)
    {
        var row = Walked(before, cursorAt: Day(10), copiesFrom: Day(8));

        Assert.That(MigrationOperatorCommands.ResumeRow(row), Is.EqualTo(row with { State = after }));
    }

    [Test]
    public void An_earlier_date_reopens_a_Complete_row_keeping_cursor_counts_and_StartedAt()
    {
        var complete = Walked(MigrationCategoryState.Complete, cursorAt: Day(10), copiesFrom: Day(8)) with { SettledAt = Day(18), LastError = "an outage message left by an earlier start" };

        var moved = MigrationOperatorCommands.MoveCopiesFromRow(complete, Day(4), Now);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved.State, Is.EqualTo(MigrationCategoryState.InProgress), "the walk can read further back, so Done becomes Copying");
            Assert.That(moved.CopiesFrom, Is.EqualTo(Day(4)));
            Assert.That(moved.SettledAt, Is.Null);
            Assert.That(moved.LastError, Is.Null);
            Assert.That(moved.SourceTotal, Is.Null, "the reopened row reads again, so the next run estimates the new range");
            Assert.That(moved with { State = complete.State, SettledAt = complete.SettledAt, LastError = complete.LastError, StartedWindowSeconds = complete.StartedWindowSeconds, SourceTotal = complete.SourceTotal }, Is.EqualTo(complete),
                "the cursor, the counts, the skip reasons, StartedAt and LastProgressAt are kept, so nothing is read again");
        }
    }

    [Test]
    public void An_earlier_date_the_walk_already_passed_leaves_a_Complete_row_Complete()
    {
        var complete = Walked(MigrationCategoryState.Complete, cursorAt: Day(3), copiesFrom: Day(8));

        var moved = MigrationOperatorCommands.MoveCopiesFromRow(complete, Day(4), Now);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved.State, Is.EqualTo(MigrationCategoryState.Complete), "a reopen that could read nothing would only settle again");
            Assert.That(moved.CopiesFrom, Is.EqualTo(Day(4)));
            Assert.That(moved.SourceTotal, Is.EqualTo(complete.SourceTotal));
        }
    }

    [Test]
    public void A_later_date_leaves_a_Complete_row_Complete()
    {
        var complete = Walked(MigrationCategoryState.Complete, cursorAt: Day(10), copiesFrom: Day(8));

        var moved = MigrationOperatorCommands.MoveCopiesFromRow(complete, Day(12), Now);

        Assert.That(moved, Is.EqualTo(complete with { StartedWindowSeconds = WindowBackTo(Day(12)) }), "rows already copied stay in SQL and nothing is read");
    }

    [TestCase(MigrationCategoryState.Halted)]
    [TestCase(MigrationCategoryState.CompleteWithErrors)]
    public void A_date_on_a_retryable_failed_row_changes_only_the_date(MigrationCategoryState state)
    {
        var failed = Walked(state, cursorAt: Day(10), copiesFrom: Day(8), categoryId: MigrationCategoryIds.ArchivedAndResolvedFailedMessages) with { LastError = "Halted: too many skips" };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationOperatorCommands.MoveCopiesFromRow(failed, Day(4), Now), Is.EqualTo(failed with { StartedWindowSeconds = WindowBackTo(Day(4)) }), "a Failed row waits for the operator, and the date applies after a retry");
            Assert.That(MigrationOperatorCommands.MoveCopiesFromRow(failed, Day(12), Now), Is.EqualTo(failed with { StartedWindowSeconds = WindowBackTo(Day(12)) }));
        }
    }

    [Test]
    public void A_date_on_a_row_no_run_has_stamped_counts_back_from_now()
    {
        var row = Walked(MigrationCategoryState.NotStarted, cursorAt: Day(10), copiesFrom: null) with { Cursor = null, StartedAt = null };

        var moved = MigrationOperatorCommands.MoveCopiesFromRow(row, Day(4), Now);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved.StartedAt, Is.EqualTo(Now));
            Assert.That(moved.CopiesFrom, Is.EqualTo(Day(4)));
        }
    }

    [TestCase(MigrationCategoryState.NotStarted, 10, 4, true, TestName = "A row that has not started reads again")]
    [TestCase(MigrationCategoryState.InProgress, 10, 4, true, TestName = "A row copying with its cursor before the new date reads again")]
    [TestCase(MigrationCategoryState.Paused, 10, 4, true, TestName = "A paused row with its cursor before the new date reads again once resumed")]
    [TestCase(MigrationCategoryState.InProgress, 10, 12, false, TestName = "A row copying with its cursor behind the new date settles without reading")]
    public void A_change_clears_the_source_total_only_when_the_row_reads_again(MigrationCategoryState state, int cursorDay, int newDay, bool cleared)
    {
        var row = Walked(state, cursorAt: Day(cursorDay), copiesFrom: Day(8), categoryId: MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        var moved = MigrationOperatorCommands.MoveCopiesFromRow(row, Day(newDay), Now);

        Assert.That(moved.SourceTotal, cleared ? Is.Null : Is.EqualTo(row.SourceTotal), "a total cleared on a row that never reads again would stay empty for the rest of the copy");
    }

    [Test]
    public void Null_is_earlier_than_any_date()
    {
        var complete = Walked(MigrationCategoryState.Complete, cursorAt: Day(3), copiesFrom: Day(8));

        var moved = MigrationOperatorCommands.MoveCopiesFromRow(complete, null, Now);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved.State, Is.EqualTo(MigrationCategoryState.InProgress), "no lower bound always lets the walk read further back");
            Assert.That(moved.CopiesFrom, Is.Null);
        }
    }

    [Test]
    public void A_date_on_a_row_that_never_had_one_is_later_than_no_lower_bound()
    {
        var complete = Walked(MigrationCategoryState.Complete, cursorAt: Day(10), copiesFrom: null);

        Assert.That(MigrationOperatorCommands.MoveCopiesFromRow(complete, Day(4), Now).State, Is.EqualTo(MigrationCategoryState.Complete));
    }

    [Test]
    public void MoveCopiesFromRow_refuses_a_row_no_date_can_take_effect_on()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => MigrationOperatorCommands.MoveCopiesFromRow(Walked(MigrationCategoryState.Abandoned, Day(10), Day(8)), Day(4), Now), Throws.ArgumentException);
            Assert.That(() => MigrationOperatorCommands.MoveCopiesFromRow(Walked(MigrationCategoryState.Halted, Day(10), Day(8)), Day(4), Now), Throws.ArgumentException, "a Failed event log cannot be retried, so its date would never apply");
        }
    }

    static DateTime Day(int day) => new(2026, 11, day, 0, 0, 0, DateTimeKind.Utc);

    static readonly DateTime Now = Day(19);

    static readonly DateTime WalkStartedAt = Day(16);

    static long? WindowBackTo(DateTime? copiesFrom) => copiesFrom is { } date ? (WalkStartedAt.Ticks - date.Ticks) / TimeSpan.TicksPerSecond : null;

    static MigrationCheckpoint Walked(MigrationCategoryState state, DateTime cursorAt, DateTime? copiesFrom, string categoryId = MigrationCategoryIds.EventLog) =>
        new(categoryId, state, new MigrationDateCursor(cursorAt, "Rows/1").ToString(), 120, 3, 500,
            new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.BlankGroupComment] = 3 }, WalkStartedAt, Day(17), null, null, AlreadyPresentCount: 7, Version: 9, StartedWindowSeconds: WindowBackTo(copiesFrom));
}