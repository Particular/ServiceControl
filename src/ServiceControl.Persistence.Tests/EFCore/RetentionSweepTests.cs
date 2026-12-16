namespace ServiceControl.Persistence.Tests;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NServiceBus.CustomChecks;
using NUnit.Framework;
using ServiceControl.EventLog;
using ServiceControl.MessageFailures;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.Entities;
using ServiceControl.Persistence.EFCore.Infrastructure;
using ServiceControl.Persistence.EFCore.Infrastructure.Metrics;
using ServiceControl.Persistence.Infrastructure;

class RetentionSweepTests : ErrorIngestionTestBase
{
    readonly CancelAfterBatchDelete cancelAfterBatchDelete = new();
    readonly CancelDuringNextQuery cancelDuringNextQuery = new();
    readonly FailCheckpointReads failCheckpointReads = new();
    readonly HoldSweep holdSweep = new();

    public RetentionSweepTests()
    {
        var registerBodyStorage = RegisterServices;
        RegisterServices = services =>
        {
            registerBodyStorage(services);
            PersistenceTestsContext.InterceptDatabaseCommands(services, cancelAfterBatchDelete);
            PersistenceTestsContext.InterceptDatabaseCommands(services, cancelDuringNextQuery);
            PersistenceTestsContext.InterceptDatabaseCommands(services, failCheckpointReads);
            PersistenceTestsContext.InterceptDatabaseCommands(services, holdSweep);
        };
    }

    [SetUp]
    public void SetRetention() => EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(30);

    [Test]
    public async Task Deletes_resolved_and_archived_rows_past_the_cutoff()
    {
        var oldResolved = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31));
        var oldArchived = await SeedFailedMessage(FailedMessageStatus.Archived, Now.AddDays(-31));

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(oldResolved), Is.Null);
            Assert.That(await FindFailedMessage(oldArchived), Is.Null);
        }
    }

    [Test]
    public async Task Keeps_resolved_and_archived_rows_within_the_cutoff()
    {
        var recentResolved = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-29));
        var recentArchived = await SeedFailedMessage(FailedMessageStatus.Archived, Now.AddDays(-29));

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(recentResolved), Is.Not.Null);
            Assert.That(await FindFailedMessage(recentArchived), Is.Not.Null);
        }
    }

    [Test]
    public async Task Never_deletes_unresolved_or_retry_issued_rows_however_old()
    {
        var ancientUnresolved = await SeedFailedMessage(FailedMessageStatus.Unresolved, Now.AddYears(-5));
        var ancientRetryIssued = await SeedFailedMessage(FailedMessageStatus.RetryIssued, Now.AddYears(-5));

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(ancientUnresolved), Is.Not.Null);
            Assert.That(await FindFailedMessage(ancientRetryIssued), Is.Not.Null);
        }
    }

    [Test]
    public async Task Shrinking_the_retention_takes_effect_on_the_next_run()
    {
        var message = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-20));

        await RunRetentionSweep();
        Assert.That(await FindFailedMessage(message), Is.Not.Null, "20 days old is still within the 30 day retention");

        // No row rewrite, only the setting changes; the next run recomputes the cutoff.
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(10);

        await RunRetentionSweep();
        Assert.That(await FindFailedMessage(message), Is.Null, "now past the shrunk 10 day retention");
    }

    [Test]
    public async Task Deletes_the_external_bodies_of_swept_rows_only()
    {
        var externalBody = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31), bodyStoredExternally: true);
        var inlineBody = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31), bodyStoredExternally: false);

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RecordedBodies.Deleted, Does.Contain(externalBody.ToString()), "the external body must be deleted");
            Assert.That(RecordedBodies.Deleted, Does.Not.Contain(inlineBody.ToString()), "an inline body needs no external cleanup");
        }
    }

    [Test]
    public async Task Also_removes_the_group_rows_of_swept_messages()
    {
        var message = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31));
        await Store(new FailedMessageGroupEntity { FailedMessageUniqueId = message, GroupId = "group-1", Title = "t", Type = "Message Type" });

        await RunRetentionSweep();

        Assert.That(await GetGroups(message), Is.Empty, "the cascade must remove the group rows");
    }

    [Test]
    public async Task Keeps_the_row_of_a_body_that_cannot_be_deleted()
    {
        var unluckyBody = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31), bodyStoredExternally: true);
        RecordedBodies.FailDeleteFor.Add(unluckyBody.ToString());

        using var recorded = ListenToRetentionMetrics();

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(unluckyBody), Is.Not.Null, "deleting the row would leave the body with nothing to name it");
            Assert.That(recorded.Cycles(RetentionEntity.FailedMessages).Select(cycle => cycle.Result), Is.EqualTo(new[] { "failed" }));
            Assert.That(recorded.Cycles(RetentionEntity.EventLog).Select(cycle => cycle.Result), Is.EqualTo(new[] { "success" }));
        }
    }

    [Test]
    public async Task Retries_a_body_that_could_not_be_deleted_on_the_next_sweep()
    {
        var unluckyBody = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31), bodyStoredExternally: true);
        RecordedBodies.FailDeleteFor.Add(unluckyBody.ToString());

        await RunRetentionSweep();

        RecordedBodies.FailDeleteFor.Clear();

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(unluckyBody), Is.Null);
            Assert.That(RecordedBodies.Deleted, Does.Contain(unluckyBody.ToString()));
        }
    }

    [Test]
    public async Task Deletes_comments_of_groups_that_no_longer_have_messages()
    {
        var expired = await SeedFailedMessage(FailedMessageStatus.Archived, Now.AddDays(-31));
        var groupId = await SeedGroup(expired);

        await GroupsStore.EditComment(groupId, "Raised with the shipping team");

        await RunRetentionSweep();

        Assert.That(await FindGroupComment(groupId), Is.Null);
    }

    [Test]
    public async Task Keeps_comments_of_groups_that_still_have_messages()
    {
        var live = await SeedFailedMessage(FailedMessageStatus.Unresolved, Now);
        var groupId = await SeedGroup(live);

        await GroupsStore.EditComment(groupId, "Raised with the shipping team");

        await RunRetentionSweep();

        Assert.That(await FindGroupComment(groupId), Is.Not.Null);
    }

    [Test]
    public async Task Archived_messages_are_swept_after_the_archiver_updates_the_timestamp()
    {
        var groupId = Guid.NewGuid().ToString();
        var messageId = await SeedFailedMessage(FailedMessageStatus.Unresolved, Now.AddDays(-40));
        await Store(new FailedMessageGroupEntity { FailedMessageUniqueId = messageId, GroupId = groupId, Title = "t", Type = "Message Type" });

        await ArchiveMessages.ArchiveAllInGroup(groupId);

        var archived = await FindFailedMessage(messageId);
        Assert.That(archived, Is.Not.Null);
        Assert.That(archived!.Status, Is.EqualTo(FailedMessageStatus.Archived));
        Assert.That(archived.StatusChangedAt, Is.EqualTo(Now), "the archiver should stamp the current fake time");

        // The archiver reset the timestamp to Now, so the message is back inside the retention window.
        // Only after the clock advances past the retention period can the sweeper remove it.
        AdvanceClock(TimeSpan.FromDays(31));

        await RunRetentionSweep();

        Assert.That(await FindFailedMessage(messageId), Is.Null);
    }

    [Test]
    public async Task Archived_messages_are_swept_after_the_lifecycle_store_updates_the_timestamp()
    {
        var messageId = await SeedFailedMessage(FailedMessageStatus.Unresolved, Now.AddDays(-40));

        await FailedMessageLifecycleStore.MarkAsArchived(messageId.ToString());

        var archived = await FindFailedMessage(messageId);
        Assert.That(archived, Is.Not.Null);
        Assert.That(archived!.Status, Is.EqualTo(FailedMessageStatus.Archived));
        Assert.That(archived.StatusChangedAt, Is.EqualTo(Now), "the lifecycle store should stamp the current fake time");

        AdvanceClock(TimeSpan.FromDays(31));

        await RunRetentionSweep();

        Assert.That(await FindFailedMessage(messageId), Is.Null);
    }

    [Test]
    public async Task Resolved_messages_are_swept_after_the_lifecycle_store_updates_the_timestamp()
    {
        var messageId = await SeedFailedMessage(FailedMessageStatus.Unresolved, Now.AddDays(-40));

        Assert.That(await FailedMessageLifecycleStore.MarkAsResolved(messageId.ToString()), Is.True);

        var resolved = await FindFailedMessage(messageId);
        Assert.That(resolved, Is.Not.Null);
        Assert.That(resolved!.Status, Is.EqualTo(FailedMessageStatus.Resolved));
        Assert.That(resolved.StatusChangedAt, Is.EqualTo(Now), "the lifecycle store should stamp the current fake time");

        AdvanceClock(TimeSpan.FromDays(31));

        await RunRetentionSweep();

        Assert.That(await FindFailedMessage(messageId), Is.Null);
    }

    [Test]
    public async Task Counts_the_rows_it_deletes()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);

        await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31));
        await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-29));
        await Store(EventLogRow("expired", Now.AddDays(-15)));

        var expiredWithGroup = await SeedFailedMessage(FailedMessageStatus.Archived, Now.AddDays(-31));
        await GroupsStore.EditComment(await SeedGroup(expiredWithGroup), "Raised with the shipping team");

        using var recorded = ListenToRetentionMetrics();

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.RowsDeleted(RetentionEntity.FailedMessages), Is.EqualTo(2), "the 29 day old message is still within retention");
            Assert.That(recorded.RowsDeleted(RetentionEntity.EventLog), Is.EqualTo(1));
            Assert.That(recorded.RowsDeleted(RetentionEntity.GroupComments), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Records_a_successful_cycle_for_every_pass()
    {
        using var recorded = ListenToRetentionMetrics();

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.Cycles(RetentionEntity.FailedMessages).Select(cycle => cycle.Result), Is.EqualTo(new[] { "success" }));
            Assert.That(recorded.Cycles(RetentionEntity.EventLog).Select(cycle => cycle.Result), Is.EqualTo(new[] { "success" }));
            Assert.That(recorded.Cycles(RetentionEntity.GroupComments).Select(cycle => cycle.Result), Is.EqualTo(new[] { "success" }));
            Assert.That(recorded.ConsecutiveFailures(RetentionEntity.FailedMessages), Is.Zero);
        }
    }

    [Test]
    public async Task Reports_zero_deleted_rows_when_there_is_nothing_to_sweep()
    {
        using var recorded = ListenToRetentionMetrics();

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.Of(RetentionMetrics.RowsDeletedInstrumentName, RetentionEntity.FailedMessages), Is.Not.Empty);
            Assert.That(recorded.Of(RetentionMetrics.RowsDeletedInstrumentName, RetentionEntity.EventLog), Is.Not.Empty);
            Assert.That(recorded.Of(RetentionMetrics.RowsDeletedInstrumentName, RetentionEntity.GroupComments), Is.Not.Empty);
            Assert.That(recorded.RowsDeleted(RetentionEntity.FailedMessages), Is.Zero);
        }
    }

    [Test]
    public async Task A_failing_pass_does_not_stop_the_others()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);
        await Store(EventLogRow("expired", Now.AddDays(-15)));

        // Subtracting this from the clock cannot be represented, so the failed messages pass throws
        // before it reaches the database.
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(1_000_000);

        using var recorded = ListenToRetentionMetrics();

        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.Cycles(RetentionEntity.FailedMessages).Select(cycle => cycle.Result), Is.EqualTo(new[] { "failed" }));
            Assert.That(recorded.ConsecutiveFailures(RetentionEntity.FailedMessages), Is.EqualTo(1));
            Assert.That(recorded.Cycles(RetentionEntity.EventLog).Select(cycle => cycle.Result), Is.EqualTo(new[] { "success" }));
            Assert.That(recorded.Cycles(RetentionEntity.GroupComments).Select(cycle => cycle.Result), Is.EqualTo(new[] { "success" }));
            Assert.That(await GetRemainingMarkers(), Does.Not.Contain("expired"));
        }
    }

    [Test]
    public async Task A_failing_pass_is_tracked()
    {
        // Subtracting this from the clock cannot be represented, so the failed messages pass throws
        // before it reaches the database.
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(1_000_000);

        await RunRetentionSweep();

        var failure = ServiceProvider.GetRequiredService<RetentionSweepCustomCheck.State>().GetFailures().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.Key, Is.EqualTo(RetentionEntity.FailedMessages));
            Assert.That(failure.Value, Is.Not.Empty);
        }
    }

    RecordedRetentionMetrics ListenToRetentionMetrics() => new(ServiceProvider.GetRequiredService<IMeterFactory>());

    async Task<string> SeedGroup(Guid uniqueMessageId)
    {
        var groupId = Guid.NewGuid().ToString();

        await Store(new FailedMessageGroupEntity
        {
            FailedMessageUniqueId = uniqueMessageId,
            GroupId = groupId,
            Title = "ShippingFailed",
            Type = "Message Type"
        });

        return groupId;
    }

    async Task<Guid> SeedFailedMessage(FailedMessageStatus status, DateTime statusChangedAt, bool bodyStoredExternally = false)
    {
        var id = Guid.NewGuid();

        await Store(new FailedMessageEntity
        {
            UniqueMessageId = id,
            Status = status,
            StatusChangedAt = statusChangedAt,
            LastModified = statusChangedAt,
            NumberOfProcessingAttempts = 1,
            FirstTimeOfFailure = statusChangedAt,
            LastTimeOfFailure = statusChangedAt,
            LastAttemptedAt = statusChangedAt,
            IsSystemMessage = false,
            HeadersJson = "{}",
            BodyStoredExternally = bodyStoredExternally,
            BodySize = 0,
            FailingEndpointAddress = "Shipping"
        });

        return id;
    }

    [Test]
    public async Task Deletes_event_log_items_past_the_events_cutoff()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);

        await Store(EventLogRow("expired", Now.AddDays(-15)));
        await Store(EventLogRow("fresh", Now.AddDays(-13)));

        await RunRetentionSweep();

        var remaining = await GetRemainingMarkers();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(remaining, Does.Not.Contain("expired"));
            Assert.That(remaining, Does.Contain("fresh"));
        }
    }

    [Test]
    public async Task Event_log_retention_is_independent()
    {
        // A 30 day error retention must not keep a 1 day event log item alive.
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(30);
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(1);

        await Store(EventLogRow("old-event", Now.AddDays(-2)));

        await RunRetentionSweep();

        Assert.That(await GetRemainingMarkers(), Does.Not.Contain("old-event"));
    }

    [Test]
    public async Task Sweeping_event_log_items_changes_the_version()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);

        await Store(EventLogRow("expired", Now.AddDays(-15)));
        await Store(EventLogRow("fresh", Now.AddDays(-1)));

        var versionBefore = (await EventLogDataStore.GetEventLogItems(new PagingInfo())).QueryStats.Version;

        await RunRetentionSweep();

        var after = await EventLogDataStore.GetEventLogItems(new PagingInfo());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.QueryStats.TotalCount, Is.EqualTo(1));
            // The count term of the version exists precisely so that retention invalidates client caches.
            Assert.That(after.QueryStats.Version.Matches(versionBefore), Is.False);
        }
    }

    [Test]
    public async Task Sweeping_failed_messages_changes_the_version()
    {
        await SeedFailedMessage(FailedMessageStatus.Archived, Now.AddDays(-31));
        await SeedFailedMessage(FailedMessageStatus.Archived, Now.AddDays(-1));

        var versionBefore = (await FailedMessageQueryStore.GetFailedMessagesStats(null, null, null)).Version;

        await RunRetentionSweep();

        var after = await FailedMessageQueryStore.GetFailedMessagesStats(null, null, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.TotalCount, Is.EqualTo(1));
            Assert.That(after.Version.Matches(versionBefore), Is.False);
        }
    }

    static EventLogItemEntity EventLogRow(string marker, DateTime raisedAt) => new()
    {
        Description = marker,
        Severity = Severity.Info,
        RaisedAt = raisedAt,
        RelatedTo = [],
        Category = "Recoverability",
        EventType = "MessageFailed"
    };

    async Task<List<string>> GetRemainingMarkers()
    {
        var items = (await EventLogDataStore.GetEventLogItems(new PagingInfo(page: 1, pageSize: 100))).Results;
        return [.. items.Select(i => i.Description)];
    }

    IRetentionSweeper GetSweeper() => ServiceProvider.GetRequiredService<IRetentionSweeper>();

    // The sweeps under test delete at most a few batches, so the wait returns within a second or two
    // when nothing is wrong. On CI a batch delete can stall for over ten seconds, because every
    // parallel test schema shares one full-text catalog and a delete on the full-text indexed table
    // waits for the other tests' index DDL. The default 10 second budget lost that race, so this one
    // is larger. It only costs time when the sweep is stuck.
    static readonly TimeSpan SweepWaitBudget = TimeSpan.FromSeconds(60);

    async Task WaitForManualSweepToFinish()
    {
        var sweeper = GetSweeper();
        await WaitUntil(() => Task.FromResult(!sweeper.GetStatus().IsRunning),
            "the manual sweep to finish", SweepWaitBudget);
    }

    [Test]
    public async Task Manual_sweep_uses_the_caller_supplied_error_cutoff_to_delete_early()
    {
        // 20 days old is within the 30 day configured retention, so the scheduled sweep would keep it.
        // A caller-supplied cutoff of 15 days ago is earlier than the message, so the manual sweep deletes it.
        var message = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-20));

        var attempt = await GetSweeper().TryStartManualSweep(Now.AddDays(-15), null);

        await WaitForManualSweepToFinish();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempt.Outcome, Is.EqualTo(RetentionSweepStatus.Started));
            Assert.That(await FindFailedMessage(message), Is.Null,
                "the caller-supplied cutoff overrides the configured retention derivation");
        }
    }

    [Test]
    public async Task Manual_sweep_uses_the_caller_supplied_events_cutoff()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);

        // 10 days old is within the 14 day configured events retention; a caller cutoff of 5 days ago deletes it.
        await Store(EventLogRow("to-delete", Now.AddDays(-10)));
        await Store(EventLogRow("to-keep", Now.AddDays(-3)));

        await GetSweeper().TryStartManualSweep(null, Now.AddDays(-5));

        await WaitForManualSweepToFinish();

        var remaining = await GetRemainingMarkers();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(remaining, Does.Not.Contain("to-delete"));
            Assert.That(remaining, Does.Contain("to-keep"));
        }
    }

    [Test]
    public async Task Manual_sweep_with_null_cutoffs_keeps_the_default_derivation()
    {
        // No cutoff supplied => derive from settings as the scheduled path does. 29 days old is within 30 days.
        var withinRetention = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-29));
        var pastRetention = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31));

        await GetSweeper().TryStartManualSweep(null, null);

        await WaitForManualSweepToFinish();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(withinRetention), Is.Not.Null);
            Assert.That(await FindFailedMessage(pastRetention), Is.Null);
        }
    }

    [Test]
    public async Task Manual_sweep_runs_in_the_background_and_reports_status()
    {
        await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31));

        var sweeper = GetSweeper();
        var attempt = await sweeper.TryStartManualSweep(Now.AddDays(-30), null);

        Assert.That(attempt.Outcome, Is.EqualTo(RetentionSweepStatus.Started));
        Assert.That(attempt.StartedAt, Is.Not.Null);

        await WaitForManualSweepToFinish();

        var status = sweeper.GetStatus();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.IsRunning, Is.False);
            Assert.That(status.LastStartedAt, Is.Not.Null);
            Assert.That(status.LastFinishedAt, Is.Not.Null);
            Assert.That(status.LastErrorCutoff, Is.Not.Null);
            Assert.That(status.LastOutcome, Is.EqualTo(RetentionSweepOutcome.Succeeded));
            Assert.That(status.LastError, Is.Null);
        }
    }

    [Test]
    public async Task Manual_sweep_with_failing_passes_reports_failed_with_every_error()
    {
        // Subtracting these from the clock cannot be represented, so both passes throw.
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(1_000_000);
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(1_000_000);

        var sweeper = GetSweeper();
        await sweeper.TryStartManualSweep(null, null);

        await WaitForManualSweepToFinish();

        var status = sweeper.GetStatus();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.LastOutcome, Is.EqualTo(RetentionSweepOutcome.Failed));
            Assert.That(status.LastError, Does.Contain(nameof(RetentionEntity.FailedMessages)));
            Assert.That(status.LastError, Does.Contain(nameof(RetentionEntity.EventLog)));
            Assert.That(status.LastFinishedAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task Scheduled_sweep_with_a_failing_pass_reports_failed()
    {
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(1_000_000);

        await RunRetentionSweep();

        var status = GetSweeper().GetStatus();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.LastOutcome, Is.EqualTo(RetentionSweepOutcome.Failed));
            Assert.That(status.LastFinishedAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task A_cancelled_sweep_keeps_the_errors_of_passes_that_failed_first()
    {
        // Subtracting this from the clock cannot be represented, so the failed messages pass fails before the first delete.
        // The interceptor cancels the sweep at that delete, so the failure is recorded before the cancellation.
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(1_000_000);

        using var cancellation = new CancellationTokenSource();
        cancelAfterBatchDelete.Cancellation = cancellation;

        var sweeper = GetSweeper();
        await sweeper.TryStartManualSweep(null, null, cancellation.Token);

        await WaitForManualSweepToFinish();

        var status = sweeper.GetStatus();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.LastOutcome, Is.EqualTo(RetentionSweepOutcome.Cancelled));
            Assert.That(status.LastError, Does.Contain(nameof(RetentionEntity.FailedMessages)));
        }
    }

    [Test]
    public async Task Starting_a_sweep_clears_the_previous_run_s_outcome()
    {
        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(1_000_000);

        var sweeper = GetSweeper();
        await sweeper.TryStartManualSweep(null, null);
        await WaitForManualSweepToFinish();

        var previous = sweeper.GetStatus();

        EFSettings.ErrorRetentionPeriod = TimeSpan.FromDays(30);

        // Against an empty database the sweep can finish before the status is read.
        holdSweep.Arm();
        var second = await sweeper.TryStartManualSweep(null, null);
        var running = sweeper.GetStatus();
        holdSweep.Release();

        await WaitForManualSweepToFinish();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Outcome, Is.EqualTo(RetentionSweepStatus.Started));
            Assert.That(previous.LastOutcome, Is.EqualTo(RetentionSweepOutcome.Failed));
            Assert.That(previous.LastError, Is.Not.Null);
            Assert.That(previous.LastFinishedAt, Is.Not.Null);
            Assert.That(running.IsRunning, Is.True);
            Assert.That(running.LastOutcome, Is.Null);
            Assert.That(running.LastError, Is.Null);
            Assert.That(running.LastFinishedAt, Is.Null);
        }
    }

    [Test]
    public async Task A_second_manual_sweep_is_refused_while_one_is_running()
    {
        // Seed enough rows to force multiple delete batches so the first sweep is still running when the
        // second, synchronous call is made. The single-flight lock is held from the moment the first call
        // returns Started until the background body completes.
        await SeedMoreThanOneBatchOfExpiredMessages();

        var sweeper = GetSweeper();
        var first = await sweeper.TryStartManualSweep(Now.AddDays(-30), null);
        // Immediately request a second sweep on the same thread while the first is still deleting.
        var second = await sweeper.TryStartManualSweep(Now.AddDays(-30), null);

        await WaitForManualSweepToFinish();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Outcome, Is.EqualTo(RetentionSweepStatus.Started),
                "the first call should start the sweep");
            Assert.That(second.Outcome, Is.EqualTo(RetentionSweepStatus.AlreadyRunning),
                "a second sweep must not run in parallel with the first");
        }
    }

    [Test]
    public async Task A_sweep_cancelled_between_batches_is_recorded_as_cancelled()
    {
        await SeedMoreThanOneBatchOfExpiredMessages();

        using var cancellation = new CancellationTokenSource();
        cancelAfterBatchDelete.Cancellation = cancellation;
        using var recorded = ListenToRetentionMetrics();

        var sweeper = GetSweeper();
        await sweeper.TryStartManualSweep(Now.AddDays(-30), null, cancellation.Token);

        await WaitForManualSweepToFinish();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.Cycles(RetentionEntity.FailedMessages).Select(cycle => cycle.Result), Is.EqualTo(new[] { "cancelled" }));
            Assert.That(recorded.Cycles(RetentionEntity.EventLog), Is.Empty, "the sweep must stop at the pass that was cut short");
            Assert.That(recorded.Cycles(RetentionEntity.GroupComments), Is.Empty, "the sweep must stop at the pass that was cut short");
            Assert.That(sweeper.GetStatus().LastOutcome, Is.EqualTo(RetentionSweepOutcome.Cancelled));
            Assert.That(await Query(dbContext => dbContext.FailedMessages.CountAsync()), Is.EqualTo(500), "exactly one batch is deleted before the cancellation");
        }
    }

    [Test]
    public async Task An_event_log_pass_cancelled_between_batches_is_recorded_as_cancelled()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);
        await Store([.. Enumerable.Range(0, 1500).Select(i => EventLogRow($"expired-{i}", Now.AddDays(-15)))]);

        // There are no expired failed messages, so the first delete the sweep runs is an event log batch.
        using var cancellation = new CancellationTokenSource();
        cancelAfterBatchDelete.Cancellation = cancellation;
        using var recorded = ListenToRetentionMetrics();

        var sweeper = GetSweeper();
        await sweeper.TryStartManualSweep(null, null, cancellation.Token);

        await WaitForManualSweepToFinish();

        var status = sweeper.GetStatus();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.Cycles(RetentionEntity.EventLog).Select(cycle => cycle.Result), Is.EqualTo(new[] { "cancelled" }));
            Assert.That(recorded.Cycles(RetentionEntity.GroupComments), Is.Empty, "the sweep must stop at the pass that was cut short");
            Assert.That(status.LastOutcome, Is.EqualTo(RetentionSweepOutcome.Cancelled));
            Assert.That(status.LastError, Is.Null, "a cancelled pass is not an error");
            Assert.That(status.LastFinishedAt, Is.Not.Null);
            Assert.That(await Query(dbContext => dbContext.EventLogItems.CountAsync()), Is.EqualTo(500), "exactly one batch is deleted before the cancellation");
        }
    }

    [TearDown]
    public void DisarmInterceptors()
    {
        cancelAfterBatchDelete.Cancellation = null;
        cancelDuringNextQuery.Arm(null, null);
        failCheckpointReads.Armed = false;
        holdSweep.Release();
    }

    [Test]
    public async Task A_sweep_cancelled_while_a_query_runs_reports_cancelled_without_an_error()
    {
        await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31));

        using var cancellation = new CancellationTokenSource();
        cancelDuringNextQuery.Arm(cancellation, PersistenceTestsContext.SqlToDelayFor(TimeSpan.FromSeconds(20)));

        var sweeper = GetSweeper();
        await sweeper.TryStartManualSweep(null, null, cancellation.Token);

        await WaitForManualSweepToFinish();

        var status = sweeper.GetStatus();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.LastOutcome, Is.EqualTo(RetentionSweepOutcome.Cancelled));
            Assert.That(status.LastError, Is.Null, "a cancelled query is not a failed pass");
        }
    }

    [Test]
    public async Task A_failed_pass_reports_only_the_first_line_of_its_error()
    {
        var unluckyBody = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31), bodyStoredExternally: true);
        RecordedBodies.FailDeleteFor.Add(unluckyBody.ToString());
        RecordedBodies.DeleteFailureDetail = "<Error><Code>AuthorizationFailure</Code></Error>";

        await RunRetentionSweep();

        Assert.That(GetSweeper().GetStatus().LastError, Is.EqualTo($"FailedMessages: Simulated body storage failure for {unluckyBody}"));
    }

    static readonly MigrationCategoryState[] UnfinishedStates = [.. Enum.GetValues<MigrationCategoryState>().Where(state => !state.IsFinished())];

    // One of everything the sweep deletes: an expired failed message, an expired event, and a comment on a group that has no message.
    async Task<(Guid Message, string Comment)> SeedEverythingExpired()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);
        var message = await SeedFailedMessage(FailedMessageStatus.Resolved, Now.AddDays(-31), bodyStoredExternally: true);
        await Store(EventLogRow("expired", Now.AddDays(-15)));
        var commentGroup = Guid.NewGuid().ToString();
        await Store(new GroupCommentEntity { GroupId = commentGroup, Comment = "Raised with the shipping team" });
        return (message, commentGroup);
    }

    async Task AssertNothingWasDeleted((Guid Message, string Comment) seeded)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(seeded.Message), Is.Not.Null, "the failed message");
            Assert.That(RecordedBodies.Deleted, Is.Empty, "the body");
            Assert.That(await GetRemainingMarkers(), Does.Contain("expired"), "the event log item");
            Assert.That(await FindGroupComment(seeded.Comment), Is.Not.Null, "the group comment");
        }
    }

    async Task AssertEverythingWasDeleted((Guid Message, string Comment) seeded)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindFailedMessage(seeded.Message), Is.Null, "the failed message");
            Assert.That(await GetRemainingMarkers(), Does.Not.Contain("expired"), "the event log item");
            Assert.That(await FindGroupComment(seeded.Comment), Is.Null, "the group comment");
        }
    }

    [Test]
    public async Task A_sweep_deletes_nothing_while_a_category_is_unfinished([ValueSource(nameof(UnfinishedStates))] MigrationCategoryState state)
    {
        var seeded = await SeedEverythingExpired();
        await SetCheckpoint(MigrationCategoryIds.EventLog, state);

        await RunRetentionSweep();

        var status = GetSweeper().GetStatus();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.LastStartedAt, Is.Null, "a deferred check is not a sweep");
            Assert.That(status.IsRunning, Is.False);
            Assert.That(status.LastOutcome, Is.Null);
        }

        await AssertCheckFailsAsPaused();
        await AssertNothingWasDeleted(seeded);
    }

    [Test]
    public async Task A_manual_purge_deletes_nothing_and_says_why_while_a_category_is_unfinished([ValueSource(nameof(UnfinishedStates))] MigrationCategoryState state)
    {
        var seeded = await SeedEverythingExpired();
        await SetCheckpoint(MigrationCategoryIds.EventLog, state);

        var attempt = await GetSweeper().TryStartManualSweep(Now.AddDays(-1), Now.AddDays(-1));

        var status = GetSweeper().GetStatus();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempt.Outcome, Is.EqualTo(RetentionSweepStatus.Error));
            Assert.That(attempt.StartedAt, Is.Null);
            Assert.That(attempt.Reason, Does.Contain(MigrationCategoryIds.EventLog));
            Assert.That(status.LastStartedAt, Is.Null);
            Assert.That(status.IsRunning, Is.False);
        }

        await AssertCheckFailsAsPaused();
        await AssertNothingWasDeleted(seeded);
    }

    RetentionSweepCustomCheck GetRetentionCheck() =>
        ServiceProvider.GetServices<ICustomCheck>().OfType<RetentionSweepCustomCheck>().Single();

    async Task AssertCheckFailsAsPaused()
    {
        var result = await GetRetentionCheck().PerformCheck();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasFailed, Is.True);
            Assert.That(result.FailureReason, Does.Contain("The database may grow while retention is paused."));
            Assert.That(result.FailureReason, Does.Contain("Complete or Abandon these categories to resume retention."));
        }
    }

    [Test]
    public async Task A_category_the_sweeper_does_not_know_pauses_deletion_until_it_is_finished()
    {
        var seeded = await SeedEverythingExpired();
        await SetCheckpoint("CategoryFromANewerRelease", MigrationCategoryState.InProgress);

        await RunRetentionSweep();
        await AssertNothingWasDeleted(seeded);

        await SetCheckpoint("CategoryFromANewerRelease", MigrationCategoryState.Complete);
        await RunRetentionSweep();
        await AssertEverythingWasDeleted(seeded);
    }

    [Test]
    public async Task Deletion_resumes_once_every_category_is_complete_or_abandoned([Values(MigrationCategoryState.Complete, MigrationCategoryState.Abandoned)] MigrationCategoryState finished)
    {
        var seeded = await SeedEverythingExpired();
        await SetCheckpoint(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete);
        await SetCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress);

        await RunRetentionSweep();
        await AssertNothingWasDeleted(seeded);
        await AssertCheckFailsAsPaused();

        await SetCheckpoint(MigrationCategoryIds.EventLog, finished);
        await RunRetentionSweep();
        Assert.That((await GetRetentionCheck().PerformCheck()).HasFailed, Is.False);

        await AssertEverythingWasDeleted(seeded);
        Assert.That(GetSweeper().GetStatus().LastOutcome, Is.EqualTo(RetentionSweepOutcome.Succeeded));
    }

    [Test]
    public async Task A_manual_purge_runs_once_every_category_is_finished()
    {
        var seeded = await SeedEverythingExpired();
        await SetCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted);

        var paused = await GetSweeper().TryStartManualSweep(null, null);

        await SetCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Abandoned);
        var resumed = await GetSweeper().TryStartManualSweep(null, null);
        await WaitForManualSweepToFinish();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paused.Outcome, Is.EqualTo(RetentionSweepStatus.Error));
            Assert.That(resumed.Outcome, Is.EqualTo(RetentionSweepStatus.Started), "a refused purge must not take the single-flight lock");
        }

        await AssertEverythingWasDeleted(seeded);
    }

    [Test]
    public async Task A_failed_category_keeps_deletion_paused_however_many_others_are_finished()
    {
        var seeded = await SeedEverythingExpired();
        await SetCheckpoint(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete);
        await SetCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Abandoned);
        await SetCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.CompleteWithErrors);

        await RunRetentionSweep();
        await RunRetentionSweep();

        await AssertNothingWasDeleted(seeded);
    }

    [Test]
    public async Task An_orphaned_comment_survives_until_the_remaining_categories_finish()
    {
        var group = Guid.NewGuid().ToString();
        await Store(new GroupCommentEntity { GroupId = group, Comment = "Raised with the shipping team" });
        await SetCheckpoint(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete);
        await SetCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress);

        await RunRetentionSweep();
        Assert.That(await FindGroupComment(group), Is.Not.Null, "a category is still unfinished");

        await SetCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Complete);
        await RunRetentionSweep();
        Assert.That(await FindGroupComment(group), Is.Null);
    }

    [Test]
    public async Task A_sweeper_created_after_a_restart_still_finds_the_category_unfinished()
    {
        var seeded = await SeedEverythingExpired();
        await SetCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress);

        var restarted = ActivatorUtilities.CreateInstance<RetentionSweeper>(ServiceProvider);
        await restarted.SweepNow(TestContext.CurrentContext.CancellationToken);
        var attempt = await restarted.TryStartManualSweep(null, null);

        Assert.That(attempt.Outcome, Is.EqualTo(RetentionSweepStatus.Error));
        await AssertNothingWasDeleted(seeded);
    }

    [Test]
    public async Task A_sweep_that_cannot_read_the_checkpoints_deletes_nothing_and_does_not_take_the_lock()
    {
        var seeded = await SeedEverythingExpired();
        failCheckpointReads.Armed = true;

        Assert.ThrowsAsync<InvalidOperationException>(() => RunRetentionSweep());
        await AssertNothingWasDeleted(seeded);

        failCheckpointReads.Armed = false;
        await RunRetentionSweep();
        await AssertEverythingWasDeleted(seeded);
    }

    [Test]
    public async Task A_manual_purge_that_cannot_read_the_checkpoints_deletes_nothing_and_does_not_take_the_lock()
    {
        var seeded = await SeedEverythingExpired();
        failCheckpointReads.Armed = true;

        Assert.ThrowsAsync<InvalidOperationException>(() => GetSweeper().TryStartManualSweep(null, null));
        Assert.That(GetSweeper().GetStatus().LastStartedAt, Is.Null);
        await AssertNothingWasDeleted(seeded);

        failCheckpointReads.Armed = false;
        var attempt = await GetSweeper().TryStartManualSweep(null, null);
        await WaitForManualSweepToFinish();

        Assert.That(attempt.Outcome, Is.EqualTo(RetentionSweepStatus.Started));
        await AssertEverythingWasDeleted(seeded);
    }

    async Task SeedMoreThanOneBatchOfExpiredMessages()
    {
        var rows = new List<FailedMessageEntity>();
        for (var i = 0; i < 1500; i++)
        {
            rows.Add(new FailedMessageEntity
            {
                UniqueMessageId = Guid.NewGuid(),
                Status = FailedMessageStatus.Archived,
                StatusChangedAt = Now.AddDays(-31),
                LastModified = Now.AddDays(-31),
                NumberOfProcessingAttempts = 1,
                FirstTimeOfFailure = Now.AddDays(-31),
                LastTimeOfFailure = Now.AddDays(-31),
                LastAttemptedAt = Now.AddDays(-31),
                IsSystemMessage = false,
                HeadersJson = "{}",
                BodyStoredExternally = false,
                BodySize = 0,
                FailingEndpointAddress = "Shipping"
            });
        }

        await Store([.. rows]);
    }

    // PostgreSQL names the table migration_checkpoints and SQL Server MigrationCheckpoints.
    static bool ReadsCheckpoints(DbCommand command) => command.CommandText.Replace("_", "").Contains("MigrationCheckpoint", StringComparison.OrdinalIgnoreCase);

    // Fails the read of the migration checkpoints, which is the read the sweep makes before it deletes anything.
    class FailCheckpointReads : DbCommandInterceptor
    {
        public volatile bool Armed;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Armed && ReadsCheckpoints(command))
            {
                throw new InvalidOperationException("Simulated checkpoint read failure");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Holds the sweep at its first command after the checkpoint read until released.
    class HoldSweep : DbCommandInterceptor
    {
        TaskCompletionSource gate;

        public void Arm() => gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => Interlocked.Exchange(ref gate, null)?.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await WaitIfHeld(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await WaitIfHeld(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            await WaitIfHeld(command, cancellationToken);
            return result;
        }

        async Task WaitIfHeld(DbCommand command, CancellationToken cancellationToken)
        {
            if (!ReadsCheckpoints(command) && Volatile.Read(ref gate) is { } held)
            {
                await held.Task.WaitAsync(cancellationToken);
            }
        }
    }

    // Slows the next query down on the server and cancels while it runs, where SqlClient reports the
    // cancellation as a SqlException rather than an OperationCanceledException.
    class CancelDuringNextQuery : DbCommandInterceptor
    {
        CancellationTokenSource cancellation;
        string delaySql;

        public void Arm(CancellationTokenSource cancellation, string delaySql)
        {
            this.cancellation = cancellation;
            this.delaySql = delaySql;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // The sweep reads the migration checkpoints before its first query, and that read is not the one under test.
            if (!ReadsCheckpoints(command) && Interlocked.Exchange(ref cancellation, null) is { } armed)
            {
                command.CommandText = delaySql + Environment.NewLine + command.CommandText;
                armed.CancelAfter(TimeSpan.FromMilliseconds(500));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Cancels right after a delete command finishes, which is when a batch loop checks the token itself
    // rather than inside an awaited database call.
    class CancelAfterBatchDelete : DbCommandInterceptor
    {
        public CancellationTokenSource Cancellation { get; set; }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Cancellation is { IsCancellationRequested: false } armed)
            {
                await armed.CancelAsync();
            }

            return result;
        }
    }
}
