namespace ServiceControl.Migration.AcceptanceTests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using ServiceControl.EventLog;
using ServiceControl.Hosting.Commands;
using ServiceControl.MessageFailures;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.Tests;

[TestFixture]
[NonParallelizable]
class When_an_optional_category_is_started : MigrationAcceptanceTest
{
    const string SeededPrefix = "seeded in RavenDB ";

    [Test]
    public async Task The_host_copies_the_event_log_then_the_archive_in_the_background_while_the_api_answers()
    {
        var archived = new IngestedFailure();
        var eventLogItemCount = await Target.BatchSizeFor(MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)!) + 1;
        await SeedEventLogItems(eventLogItemCount);
        await SeedSource(EventLogItem(-1, DateTime.UtcNow.AddDays(-30)));
        await SeedArchived(archived);

        // Two batches, and the second write is held, so the event log is still copying after its first batch.
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await StartCategory(MigrationCategoryIds.EventLog);
        await StartCategory(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        await RunHostUntilTheApiAnswers(builder => builder.ParkMigrationWrite(MigrationCategoryIds.EventLog, 2, parked, release.Task));

        await parked.Task.WaitAsync(TimeSpan.FromMinutes(1));

        var eventLogWhileCopying = await ReadCheckpoint(MigrationCategoryIds.EventLog);
        var archiveWhileCopying = await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(eventLogWhileCopying.State, Is.Not.EqualTo(MigrationCategoryState.Complete), "the copy is held before its second batch");
            Assert.That(archiveWhileCopying.State, Is.EqualTo(MigrationCategoryState.NotStarted), "the archive is copied after the event log, so it has not begun while the event log is still copying");
        }

        release.SetResult();

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages)).State == MigrationCategoryState.Complete,
            "the background copy finished the archive",
            TimeSpan.FromMinutes(2));

        var eventLog = await ReadCheckpoint(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(eventLog.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(eventLog.StartedAt, Is.Not.Null, "the first run stamps the start that the window counts back from");
            Assert.That(eventLog.CopiedCount, Is.EqualTo(eventLogItemCount), "an item raised 30 days ago is outside the 14 day window");
            Assert.That(eventLog.SkippedCount, Is.Zero, "the window kept the old item from being read, rather than retention skipping it");
            Assert.That(await QueryTarget(db => db.EventLogItems.CountAsync(item => item.Description.StartsWith(SeededPrefix))), Is.EqualTo(eventLogItemCount));
            Assert.That((await GetFailedMessage(archived.UniqueMessageId)).Status, Is.EqualTo(FailedMessageStatus.Archived));
        }
    }

    [Test]
    public async Task A_category_this_build_cannot_copy_gets_no_row_and_nothing_is_copied()
    {
        var archived = new IngestedFailure();
        await SeedEventLogItems(3);
        await SeedArchived(archived);

        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await StartOptionalCategory(MigrationCategoryIds.UnresolvedFailedMessages);
        await RunHostUntilTheApiAnswers(builder => builder.MakeMigrationCategoriesUncopyable(
            MigrationCategoryIds.GroupComments, MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages));

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages)).State.IsFinished(),
            "the background copy finished the category that has a row");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await QueryTarget(db => db.EventLogItems.CountAsync(item => item.Description.StartsWith(SeededPrefix))), Is.Zero);
            Assert.That(await FindFailedMessage(archived.UniqueMessageId), Is.Null);
            Assert.That(await ReadCheckpoint(MigrationCategoryIds.GroupComments), Is.Null);
            Assert.That(await ReadCheckpoint(MigrationCategoryIds.EventLog), Is.Null);
            Assert.That(await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages), Is.Null);
        }

        var status = await StatusReport();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StatusLine(status, MigrationCategoryIds.EventLog), Does.Contain("Not started"));
            Assert.That(StatusLine(status, MigrationCategoryIds.ArchivedAndResolvedFailedMessages), Does.Contain("Not started"));
        }
    }

    [Test]
    public async Task Opening_the_host_starts_every_optional_category_without_an_api_call_and_the_windowed_ones_from_their_earliest_date()
    {
        var archived = new IngestedFailure();
        await SeedSource(EventLogItem(0, DateTime.UtcNow.AddHours(-1)), EventLogItem(1, DateTime.UtcNow.AddDays(-30)));
        await SeedArchived(archived);

        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await RunHostUntilTheApiAnswers();
        await WaitUntilEveryOptionalCategoryIsFinished();

        using (Assert.EnterMultipleScope())
        {
            foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional))
            {
                var row = await ReadCheckpoint(category.Id);
                var earliest = category.HasWindow
                    ? MigrationCopiesFromRules.Earliest(MigrationCopiesFromRules.RetentionFor(category.Id, Settings.EventsRetentionPeriod, Settings.ErrorRetentionPeriod), row.StartedAt.Value, null)
                    : null;

                Assert.That(row.State, Is.EqualTo(MigrationCategoryState.Complete), $"{category.Id} was started by the host and copied");
                Assert.That(row.CopiesFrom, Is.EqualTo(earliest), $"{category.Id} copies from the earliest date its retention allows, or has no date");
            }

            var eventLog = await ReadCheckpoint(MigrationCategoryIds.EventLog);
            Assert.That(eventLog.CopiedCount, Is.EqualTo(1), "the item raised 30 days ago is before the earliest date");
            Assert.That(await QueryTarget(db => db.EventLogItems.CountAsync(item => item.Description.StartsWith(SeededPrefix))), Is.EqualTo(1));
            Assert.That((await GetFailedMessage(archived.UniqueMessageId)).Status, Is.EqualTo(FailedMessageStatus.Archived));
        }
    }

    [Test]
    public async Task A_category_started_after_the_host_opened_is_copied_without_a_restart()
    {
        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await RunHostUntilTheApiAnswers(builder => builder.MakeMigrationCategoriesUncopyable(MigrationCategoryIds.GroupComments));
        await WaitUntilEveryOptionalCategoryIsFinished(MigrationCategoryIds.GroupComments);

        await SeedEventLogItems(3);
        await DeleteCheckpoint(MigrationCategoryIds.EventLog);
        await StartCategory(MigrationCategoryIds.EventLog);
        WakeOptionalCategoryCopier();

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.EventLog)).State == MigrationCategoryState.Complete,
            "the running host copied the event log started after it opened",
            TimeSpan.FromMinutes(2));

        Assert.That(await QueryTarget(db => db.EventLogItems.CountAsync(item => item.Description.StartsWith(SeededPrefix))), Is.EqualTo(3));
    }

    [Test]
    public async Task Abandoning_one_category_mid_copy_leaves_the_others_copying()
    {
        var archived = new IngestedFailure();
        await SeedEventLogItems(await Target.BatchSizeFor(MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)) + 1);
        await SeedArchived(archived);

        // Two batches, and the second write is held, so the abandon lands between the event log's batches.
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await StartCategory(MigrationCategoryIds.EventLog);
        await StartCategory(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        await RunHostUntilTheApiAnswers(builder => builder.ParkMigrationWrite(MigrationCategoryIds.EventLog, 2, parked, release.Task));

        await parked.Task.WaitAsync(TimeSpan.FromMinutes(1));

        // Stands in for ServicePulse abandoning the category while the copier is between its batches.
        var abandoned = await CheckpointStore.Upsert(MigrationOperatorCommands.Abandon(await ReadCheckpoint(MigrationCategoryIds.EventLog), DateTime.UtcNow));
        release.SetResult();

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages)).State == MigrationCategoryState.Complete,
            "the archive copied after the event log was abandoned, without a restart or a wake",
            TimeSpan.FromMinutes(2));

        using (Assert.EnterMultipleScope())
        {
            var eventLog = await ReadCheckpoint(MigrationCategoryIds.EventLog);
            Assert.That(eventLog.State, Is.EqualTo(MigrationCategoryState.Abandoned));
            Assert.That(eventLog.Version, Is.EqualTo(abandoned.Version), "the copier saved nothing over the abandon");
            Assert.That((await GetFailedMessage(archived.UniqueMessageId)).Status, Is.EqualTo(FailedMessageStatus.Archived));
        }
    }

    [Test]
    public async Task A_paused_category_stays_paused_until_resumed_and_then_finishes_from_its_cursor()
    {
        var eventLogItemCount = await Target.BatchSizeFor(MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)) + 1;
        await SeedEventLogItems(eventLogItemCount);

        // Two batches, and the second write is held, so the pause from ServicePulse lands between the event log's batches.
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await StartCategory(MigrationCategoryIds.EventLog);
        await StartCategory(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        await RunHostUntilTheApiAnswers(builder => builder.ParkMigrationWrite(MigrationCategoryIds.EventLog, 2, parked, release.Task));

        await parked.Task.WaitAsync(TimeSpan.FromMinutes(1));

        // Stands in for ServicePulse pausing the category while the copier is between its batches.
        var paused = await CheckpointStore.Upsert(await ReadCheckpoint(MigrationCategoryIds.EventLog) with { State = MigrationCategoryState.Paused });
        release.SetResult();

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages)).State == MigrationCategoryState.Complete,
            "the archive copied while the event log was paused",
            TimeSpan.FromMinutes(2));

        // A later pass, marked by the unresolved category it finishes, must leave the paused category alone.
        await StartOptionalCategory(MigrationCategoryIds.UnresolvedFailedMessages);
        WakeOptionalCategoryCopier();
        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages)).State.IsFinished(),
            "the pass after the wake finished the unresolved category");

        var stillPaused = await ReadCheckpoint(MigrationCategoryIds.EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stillPaused.State, Is.EqualTo(MigrationCategoryState.Paused));
            Assert.That(stillPaused.Version, Is.EqualTo(paused.Version), "the copier saved nothing over the pause");
        }

        // Stands in for ServicePulse resuming the category.
        _ = await CheckpointStore.Upsert(stillPaused with { State = MigrationCategoryState.InProgress });
        WakeOptionalCategoryCopier();

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.EventLog)).State == MigrationCategoryState.Complete,
            "the resumed event log finished",
            TimeSpan.FromMinutes(2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await ReadCheckpoint(MigrationCategoryIds.EventLog)).CopiedCount, Is.EqualTo(eventLogItemCount), "the resume carried on from the cursor");
            Assert.That(await QueryTarget(db => db.EventLogItems.CountAsync(item => item.Description.StartsWith(SeededPrefix))), Is.EqualTo(eventLogItemCount), "no item was copied twice");
        }
    }

    [Test]
    public async Task A_category_whose_row_cannot_be_saved_leaves_the_others_copying()
    {
        var archived = new IngestedFailure();
        await SeedEventLogItems(3);
        await SeedArchived(archived);

        await ExpectExitCode(MigrateCommand.Run(MigrationSettings(), AllowingAnUnreleasedMigration()));
        await StartCategory(MigrationCategoryIds.EventLog);
        await StartCategory(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        // The event log copies before the archive, so its failure is the one that could stop the archive.
        await RunHostUntilTheApiAnswers(builder => builder.FailEveryCheckpointSaveFor(MigrationCategoryIds.EventLog));

        await WaitUntil(
            async () => (await ReadCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages)).State == MigrationCategoryState.Complete,
            "the archive copied although the event log failed in the same pass",
            TimeSpan.FromMinutes(2));

        Assert.That((await GetFailedMessage(archived.UniqueMessageId)).Status, Is.EqualTo(FailedMessageStatus.Archived));
    }

    [Test]
    public async Task The_status_report_shows_the_counted_total_and_leaves_it_blank_when_nothing_counted_the_category()
    {
        await SeedCheckpoint(new MigrationCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete, null, 3, 0, 7, null, DateTime.UtcNow, null, DateTime.UtcNow, null));
        await SeedCheckpoint(new MigrationCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Complete, null, 3, 0, null, null, DateTime.UtcNow, null, DateTime.UtcNow, null));

        var status = await StatusReport();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TotalColumn(status, MigrationCategoryIds.EventLog), Is.EqualTo("7"));
            Assert.That(TotalColumn(status, MigrationCategoryIds.ArchivedAndResolvedFailedMessages), Is.Empty);
        }
    }

    static string TotalColumn(string report, string categoryId)
    {
        var end = report.Split(Environment.NewLine).Single(line => line.StartsWith("Category ")).IndexOf("Total", StringComparison.Ordinal) + "Total".Length;
        return StatusLine(report, categoryId)[(end - 10)..end].Trim();
    }

    async Task<string> StatusReport()
    {
        var original = Console.Out;
        using var captured = new StringWriter();
        Console.SetOut(captured);

        try
        {
            await MigrationStatusCommand.Report(Settings, AllowingAnUnreleasedMigration());
        }
        finally
        {
            Console.SetOut(original);
        }

        return captured.ToString();
    }

    static string StatusLine(string report, string categoryId) =>
        report.Split(Environment.NewLine).Single(line => line.StartsWith(categoryId + " "));

    // The row is written with no StartedAt, so the engine's first run stamps it.
    Task StartCategory(string categoryId) =>
        SeedCheckpoint(new MigrationCheckpoint(categoryId, MigrationCategoryState.NotStarted, null, 0, 0, null, null, null, null, null, null)
        {
            StartedWindowSeconds = (long)TimeSpan.FromDays(14).TotalSeconds
        });

    Task SeedEventLogItems(int count) =>
        SeedSource([.. Enumerable.Range(0, count).Select(index => EventLogItem(index, DateTime.UtcNow.AddHours(-1)))]);

    static (string Id, object Document) EventLogItem(int index, DateTime raisedAt) =>
        ($"EventLogItem/MessageFailures/MessageFailed/{Guid.NewGuid()}",
            new EventLogItem { Description = $"{SeededPrefix}{index}", Severity = Severity.Info, RaisedAt = raisedAt, Category = "MessageFailures", EventType = "MessageFailed" });

    // The expiry stamp goes on after the body, because SeedSourceWithBody stores no metadata, and without one the message is already past retention.
    async Task SeedArchived(IngestedFailure failure)
    {
        await SeedSourceWithBody(failure.ToFailedMessage(FailedMessageStatus.Archived), failure.Body, failure.ContentType);

        using var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase);
        var document = await session.LoadAsync<FailedMessage>($"FailedMessages/{failure.UniqueMessageIdString}");
        session.Advanced.GetMetadataFor(document)[Raven.Client.Constants.Documents.Metadata.Expires] = DateTime.UtcNow.Date.AddDays(30);
        await session.SaveChangesAsync();
    }
}
