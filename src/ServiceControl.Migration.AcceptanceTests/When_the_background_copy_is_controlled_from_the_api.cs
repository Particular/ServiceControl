namespace ServiceControl.Migration.AcceptanceTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using ServiceControl.Api.Contracts;
using ServiceControl.EventLog;
using ServiceControl.Hosting.Commands;
using ServiceControl.Persistence.DataMigration;
using MigrationCategoryKind = ServiceControl.Persistence.DataMigration.MigrationCategoryKind;
using MigrationOperatorState = ServiceControl.Api.Contracts.MigrationOperatorState;

[TestFixture]
[NonParallelizable]
class When_the_background_copy_is_controlled_from_the_api : MigrationApiAcceptanceTest
{
    const string HaltedError = "Halted by the test fixture.";
    const string SeededPrefix = "seeded in RavenDB ";

    [Test]
    public async Task A_category_started_from_the_api_copies_from_its_date_and_shows_in_the_activity_feed()
    {
        var copiesFrom = DateTime.UtcNow.Date.AddDays(-2);

        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await RunHostUntilTheApiAnswers(builder => builder.MakeMigrationCategoriesUncopyable(MigrationCategoryIds.GroupComments));
        await WaitUntilEveryOptionalCategoryIsFinished(MigrationCategoryIds.GroupComments);
        await DeleteCheckpoint(MigrationCategoryIds.EventLog);
        await SeedSource(EventLogItem(0, DateTime.UtcNow.AddHours(-1)), EventLogItem(1, copiesFrom), EventLogItem(2, copiesFrom.AddSeconds(-1)));

        var before = await Status();
        var start = await ActOn(MigrationCategoryIds.EventLog, MigrationAction.Start, copiesFrom: copiesFrom);

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.EventLog)).State == MigrationCategoryState.Complete,
            "the copier copied the event log the API started",
            TimeSpan.FromMinutes(2));

        var row = await ReadCheckpoint(MigrationCategoryIds.EventLog);
        var copied = await QueryTarget(db => db.EventLogItems.Where(item => item.Description.StartsWith(SeededPrefix)).Select(item => item.Description).ToListAsync());
        var items = await MigrationEventLogItems(nameof(MigrationCategoryStarted));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Phase, Is.EqualTo(MigrationPhase.NotStarted), "the host started every category it can copy, and the event log has no row");
            Assert.That(Category(before, MigrationCategoryIds.EventLog).OperatorState, Is.EqualTo(MigrationOperatorState.NotStarted));
            Assert.That(Category(before, MigrationCategoryIds.EventLog).AvailableActions, Is.EqualTo(new[] { MigrationAction.Start, MigrationAction.Abandon }));

            Assert.That(start.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(start.Body.Outcome, Is.EqualTo(MigrationActionOutcome.Accepted));
            Assert.That(Category(start.Body.Status, MigrationCategoryIds.EventLog).CopyRange.CopiesFrom, Is.EqualTo(copiesFrom), "the response carries the status after the start");
            Assert.That(Category(start.Body.Status, MigrationCategoryIds.EventLog).SourceTotal, Is.EqualTo(2), "the start estimates the category, so it shows its total before the copier reaches it");

            Assert.That(row.CopiesFrom, Is.EqualTo(copiesFrom), "the row keeps the date as a window back from its start");
            Assert.That(copied, Is.EquivalentTo(new[] { $"{SeededPrefix}0", $"{SeededPrefix}1" }), "an item raised on the date is copied and one a second older is not");
            Assert.That(items.Select(item => item.Description), Does.Contain(
                $"The background data migration of EventLog started, copying from {copiesFrom.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)}."));
        }
    }

    [Test]
    public async Task A_category_paused_from_the_api_stays_paused_across_a_restart_and_finishes_from_its_cursor_once_resumed()
    {
        var itemCount = await Target.BatchSizeFor(MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)) + 1;
        await SeedSource([.. Enumerable.Range(0, itemCount).Select(index => EventLogItem(index, DateTime.UtcNow.AddHours(-1)))]);

        // Two batches, and the second write is held, so the API pauses the event log between its batches.
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await RunHostUntilTheApiAnswers(builder => builder.ParkMigrationWrite(MigrationCategoryIds.EventLog, 2, parked, release.Task));

        _ = await ActOn(MigrationCategoryIds.EventLog, MigrationAction.Start);

        await parked.Task.WaitAsync(TimeSpan.FromMinutes(1));

        var before = await GetStatus();
        var pause = await ActOn(MigrationCategoryIds.EventLog, MigrationAction.Pause);
        var paused = await GetStatus();
        var pausedRow = await ReadCheckpoint(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pause.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(Category(pause.Body.Status, MigrationCategoryIds.EventLog).OperatorState, Is.EqualTo(MigrationOperatorState.Paused), "the response carries the status after the pause");
            Assert.That(Category(pause.Body.Status, MigrationCategoryIds.EventLog).AvailableActions, Is.EqualTo(new[] { MigrationAction.Resume, MigrationAction.Abandon }));
            Assert.That(pausedRow.State, Is.EqualTo(MigrationCategoryState.Paused), "the pause is the row's state, so it outlives the process");
            Assert.That(pausedRow.CopiedCount, Is.LessThan(itemCount), "the pause stopped the copy between its batches");
            Assert.That(paused.ETag, Is.Not.EqualTo(before.ETag), "the row's version is part of the tag");
        }

        await RunHostUntilTheApiAnswers();

        var afterRestart = await Status();
        var rowAfterRestart = await ReadCheckpoint(MigrationCategoryIds.EventLog);
        var resume = await ActOn(MigrationCategoryIds.EventLog, MigrationAction.Resume);

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.EventLog)).State == MigrationCategoryState.Complete,
            "the resumed event log finished",
            TimeSpan.FromMinutes(2));

        var items = await MigrationEventLogItems(nameof(MigrationCategoryResumed));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Category(afterRestart, MigrationCategoryIds.EventLog).OperatorState, Is.EqualTo(MigrationOperatorState.Paused), "a restart keeps the category paused");
            Assert.That(rowAfterRestart.Version, Is.EqualTo(pausedRow.Version), "the restarted copier saved nothing over the pause");
            Assert.That(resume.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That((await ReadCheckpoint(MigrationCategoryIds.EventLog)).CopiedCount, Is.EqualTo(itemCount), "the resume carried on from the cursor");
            Assert.That(await QueryTarget(db => db.EventLogItems.CountAsync(item => item.Description.StartsWith(SeededPrefix))), Is.EqualTo(itemCount), "no item was copied twice");
            Assert.That(items.Select(item => item.Description), Is.SupersetOf(new[]
            {
                "The background data migration of EventLog was paused.",
                "The background data migration of EventLog was resumed."
            }));
        }
    }

    [Test]
    public async Task A_category_waiting_for_the_one_it_must_follow_is_waiting_and_not_in_error()
    {
        await SeedRequiredCategoriesComplete();
        await SeedCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.Paused);
        await StartOptionalCategory(MigrationCategoryIds.GroupComments);
        await RunHostUntilTheApiAnswers(builder => builder.MakeMigrationCategoriesUncopyable(MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages));

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.GroupComments)).State == MigrationCategoryState.Blocked,
            "the copier visited the group comments and found the unresolved failed messages paused");

        var status = await Status();
        var groupComments = Category(status, MigrationCategoryIds.GroupComments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(groupComments.StoredState, Is.EqualTo(MigrationStoredState.Blocked));
            Assert.That(groupComments.OperatorState, Is.EqualTo(MigrationOperatorState.Waiting));
            Assert.That(groupComments.HasError, Is.False);
            Assert.That(groupComments.LastError, Is.Null);
            Assert.That(groupComments.AvailableActions, Is.EqualTo(new[] { MigrationAction.Pause, MigrationAction.Abandon }));
            Assert.That(Category(status, MigrationCategoryIds.UnresolvedFailedMessages).OperatorState, Is.EqualTo(MigrationOperatorState.Paused));
        }
    }

    [Test]
    public async Task A_cancel_abandons_every_background_category_left_and_finishes_the_copy()
    {
        await SeedRequiredCategoriesComplete();
        await SeedCheckpoint(FailedRow(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted, copied: 40, skipped: 2));
        await SeedCheckpoint(FailedRow(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.CompleteWithErrors, copied: 10, skipped: 1));
        await RunHostUntilTheApiAnswers(builder => builder.MakeMigrationCategoriesUncopyable(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments));

        var cancel = await Cancel();

        await WaitUntil(async () => await ReadSetting(CancelRequestedSetting) is null, "the copier carried out the cancel and deleted its marker");

        var status = await Status();
        var eventLog = await ReadCheckpoint(MigrationCategoryIds.EventLog);
        var archived = await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        var unresolved = await ReadCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages);
        var items = await MigrationEventLogItems(nameof(MigrationCancelled));
        var secondCancel = await Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancel.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(cancel.Body.Status.Phase, Is.EqualTo(MigrationPhase.Cancelling), "the copier abandons the rows after the response, so the response shows the cancel pending");
            Assert.That(cancel.Body.Status.CancelRequestedAt, Is.Not.Null);
            Assert.That(cancel.Body.Status.AvailableActions, Is.Empty);

            Assert.That(status.Phase, Is.EqualTo(MigrationPhase.Finished), "abandoned rows are finished, so nothing is left to copy");
            Assert.That(status.AvailableActions, Is.EqualTo(new[] { MigrationAction.Acknowledge }), "a finished copy waits for the operator to acknowledge it");
            Assert.That(status.CancelRequestedAt, Is.Null);
            Assert.That(status.Optional.Abandoned, Is.EqualTo(4), "the two categories this build cannot copy are abandoned too");

            Assert.That(eventLog.State, Is.EqualTo(MigrationCategoryState.Abandoned));
            Assert.That(eventLog.CopiedCount, Is.EqualTo(40), "abandoning keeps what the category copied");
            Assert.That(eventLog.SettledAt, Is.Not.Null);
            Assert.That(archived.State, Is.EqualTo(MigrationCategoryState.Abandoned));
            Assert.That(archived.CopiedCount, Is.EqualTo(10));
            Assert.That(unresolved.State, Is.EqualTo(MigrationCategoryState.Abandoned), "a category with no row gets an Abandoned one, so nothing starts it later");

            Assert.That(Single(items, nameof(MigrationCancelled)).Description, Is.EqualTo(
                "The data migration was cancelled: UnresolvedFailedMessages, GroupComments, EventLog, ArchivedAndResolvedFailedMessages abandoned after copying 50 rows."));
            Assert.That(Single(items, nameof(MigrationCancelled)).Severity, Is.EqualTo(Severity.Warning));

            Assert.That(secondCancel.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), "a cancel is final, so a second one finds nothing to cancel");
            Assert.That(secondCancel.Body.Outcome, Is.EqualTo(MigrationActionOutcome.NotAvailable));
            Assert.That(secondCancel.Body.Reason, Is.EqualTo("Every optional category is finished, so there is nothing to cancel."));
        }
    }

    [Test]
    public async Task Acknowledging_a_finished_copy_makes_the_phase_none()
    {
        await SeedRequiredCategoriesComplete();
        await AbandonBackgroundCategoriesExcept();
        await RunHostUntilTheApiAnswers();

        var before = await Status();
        var acknowledge = await Acknowledge();
        var after = await Status();
        var again = await Acknowledge();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Phase, Is.EqualTo(MigrationPhase.Finished));
            Assert.That(before.AvailableActions, Is.EqualTo(new[] { MigrationAction.Acknowledge }));
            Assert.That(acknowledge.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(acknowledge.Body.Outcome, Is.EqualTo(MigrationActionOutcome.Accepted));
            Assert.That(acknowledge.Body.Status.Phase, Is.EqualTo(MigrationPhase.None), "the response carries the status after the acknowledge");
            Assert.That(after.Phase, Is.EqualTo(MigrationPhase.None));
            Assert.That(after.AvailableActions, Is.Empty);
            Assert.That(await ReadSetting("Migration/Acknowledged"), Is.Not.Null);
            Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), "an acknowledged copy has nothing left to acknowledge");
        }
    }

    [Test]
    public async Task Acknowledging_a_copy_that_has_not_finished_is_refused()
    {
        await SeedRequiredCategoriesComplete();
        await SeedCheckpoint(FailedRow(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted, copied: 40, skipped: 2));
        await AbandonBackgroundCategoriesExcept(MigrationCategoryIds.EventLog);
        await RunHostUntilTheApiAnswers();

        var acknowledge = await Acknowledge();
        var status = await Status();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(acknowledge.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(acknowledge.Body.Outcome, Is.EqualTo(MigrationActionOutcome.NotAvailable));
            Assert.That(status.Phase, Is.EqualTo(MigrationPhase.Failed), "a refused acknowledge changes nothing");
            Assert.That(await ReadSetting("Migration/Acknowledged"), Is.Null);
        }
    }

    [Test]
    public async Task A_failed_copy_hides_its_error_from_a_reader_and_finishes_once_its_categories_are_abandoned_or_retried()
    {
        await SeedRequiredCategoriesComplete();
        await SeedCheckpoint(FailedRow(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted, copied: 40, skipped: 2));
        await SeedCheckpoint(FailedRow(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Halted, copied: 10, skipped: 1));
        await AbandonBackgroundCategoriesExcept(MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        await RunHostUntilTheApiAnswers();

        var manager = await GetStatus();
        var reader = await GetStatus(ReaderToken);
        var readerRetry = await ActOn(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationAction.Retry, ReaderToken);
        var eventLogRetry = await ActOn(MigrationCategoryIds.EventLog, MigrationAction.Retry);

        var eventLogView = Category(manager.Status, MigrationCategoryIds.EventLog);
        var archivedView = Category(manager.Status, MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        var readerView = Category(reader.Status, MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.Status.Phase, Is.EqualTo(MigrationPhase.Failed));
            Assert.That(archivedView.OperatorState, Is.EqualTo(MigrationOperatorState.Failed));
            Assert.That(archivedView.StoredState, Is.EqualTo(MigrationStoredState.Halted));
            Assert.That(archivedView.AvailableActions, Is.EqualTo(new[] { MigrationAction.Retry, MigrationAction.Abandon }));
            Assert.That(eventLogView.AvailableActions, Is.EqualTo(new[] { MigrationAction.Abandon }), "the event log cannot be retried once ServiceControl has opened on SQL");
            Assert.That(archivedView.HasError, Is.True);
            Assert.That(archivedView.LastError, Is.EqualTo(HaltedError), "an administrator holds error:migration:manage, which shows error text");

            Assert.That(reader.StatusCode, Is.EqualTo(HttpStatusCode.OK), "a reader holds error:migration:view");
            Assert.That(readerView.HasError, Is.True, "a reader still learns that an error exists");
            Assert.That(readerView.LastError, Is.Null, "a reader does not see error text");
            Assert.That(reader.ETag, Is.Not.EqualTo(manager.ETag), "two views of the same rows must never share a cached response");

            Assert.That(readerRetry.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a reader lacks error:migration:manage");
            Assert.That(eventLogRetry.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(eventLogRetry.Body.Reason, Is.EqualTo(
                "EventLog cannot be retried, because its copied rows cannot be told from live ones once ServiceControl has opened on SQL. Abandon it to keep what was copied."));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages)).State, Is.EqualTo(MigrationCategoryState.Halted), "a forbidden retry writes nothing");
            Assert.That((await ReadCheckpoint(MigrationCategoryIds.EventLog)).State, Is.EqualTo(MigrationCategoryState.Halted), "a refused retry writes nothing");
        }

        var abandon = await ActOn(MigrationCategoryIds.EventLog, MigrationAction.Abandon);
        var retry = await ActOn(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationAction.Retry);

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages)).State == MigrationCategoryState.Complete,
            "the copier copied the retried category again",
            TimeSpan.FromMinutes(2));

        var status = await Status();
        var eventLog = await ReadCheckpoint(MigrationCategoryIds.EventLog);
        var items = await MigrationEventLogItems(nameof(MigrationCategoryRetried));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(abandon.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(retry.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(eventLog.State, Is.EqualTo(MigrationCategoryState.Abandoned));
            Assert.That(eventLog.CopiedCount, Is.EqualTo(40), "abandoning keeps what the category copied");
            Assert.That(status.Phase, Is.EqualTo(MigrationPhase.Finished), "the retried category finished, and every other one was abandoned");
            Assert.That(items.Select(item => item.Description), Is.SupersetOf(new[]
            {
                "The background data migration of EventLog was abandoned after copying 40 rows.",
                "The background data migration of ArchivedAndResolvedFailedMessages was retried."
            }));
        }
    }

    async Task AbandonBackgroundCategoriesExcept(params string[] categoryIds)
    {
        foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional && !categoryIds.Contains(category.Id)))
        {
            await SeedCheckpoint(MigrationOperatorCommands.AbandonedRow(category.Id, DateTime.UtcNow));
        }
    }

    static MigrationCheckpoint FailedRow(string categoryId, MigrationCategoryState state, long copied, long skipped)
    {
        var settledAt = MigrationCopiesFromRules.ToWholeSecond(DateTime.UtcNow.AddHours(-1));

        return new MigrationCheckpoint(
            categoryId, state, null, copied, skipped, null,
            new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.RequiredValueMissing] = skipped },
            settledAt.AddHours(-1), settledAt, settledAt, HaltedError);
    }

    static (string Id, object Document) EventLogItem(int index, DateTime raisedAt) =>
        ($"EventLogItem/MessageFailures/MessageFailed/{Guid.NewGuid()}",
            new EventLogItem { Description = $"{SeededPrefix}{index}", Severity = Severity.Info, RaisedAt = raisedAt, Category = "MessageFailures", EventType = "MessageFailed" });

    static EventLogItemView Single(IReadOnlyList<EventLogItemView> items, string eventType) =>
        items.FirstOrDefault(item => item.EventType == eventType)
        ?? throw new AssertionException($"The activity feed holds no {eventType} item.");
}
