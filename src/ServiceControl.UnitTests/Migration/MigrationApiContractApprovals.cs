#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Particular.Approvals;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Infrastructure.WebApi;
using ServiceControl.Migration;
using ServiceControl.Migration.Api;
using ServiceControl.Persistence.DataMigration;
using Contracts = ServiceControl.Api.Contracts;

/// <summary>
/// The wire shape of GET /api/migration, of the action POSTs and of the copies-from PUT: one approved file per phase, one
/// for a copier stopped on an error, and one per route's outcomes. ServicePulse copies these files into its mocks, so
/// every scenario is built through the real projection, or the real API, from rows a real migration would hold.
/// </summary>
[TestFixture]
class MigrationApiContractApprovals
{
    static readonly JsonSerializerOptions Indented = new(SerializerOptions.Default) { WriteIndented = true };

    static readonly DateTime RequiredCopyStarted = new(2026, 11, 17, 22, 3, 10, DateTimeKind.Utc);
    static readonly DateTime HostOpened = new(2026, 11, 18, 1, 12, 40, DateTimeKind.Utc);
    static readonly DateTime CategoriesStarted = HostOpened.AddSeconds(5);
    static readonly DateTime CopierStarted = CategoriesStarted.AddSeconds(1);
    static readonly DateTime UnresolvedSettled = new(2026, 11, 18, 1, 14, 0, DateTimeKind.Utc);
    static readonly DateTime GroupCommentsSettled = UnresolvedSettled.AddSeconds(1);
    static readonly DateTime EventLogSettled = new(2026, 11, 18, 1, 40, 2, DateTimeKind.Utc);
    static readonly DateTime ArchivedStarted = EventLogSettled.AddSeconds(1);
    static readonly DateTime ArchivedLastProgress = new(2026, 11, 18, 2, 15, 30, DateTimeKind.Utc);
    static readonly DateTime SourceWentAway = ArchivedLastProgress.AddSeconds(9);
    static readonly DateTime OperatorActed = ArchivedLastProgress.AddSeconds(12);

    static readonly DateTime EventLogFrom = new(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime ArchivedFrom = new(2026, 11, 8, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime Later = new(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc);
    static readonly TimeSpan Patience = MigrationApiHarness.Patience;

    static readonly string[] EveryCategory = [.. MigrationCategoryRegistry.All.Select(category => category.Id)];
    static readonly string[] RequiredCategories = [.. MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Required).Select(category => category.Id)];

    [Test]
    public void None() =>
        Approver.Verify(Json(Status([], Copier(MigrationCopierRunState.Idle), hostOpenedAt: null)));

    [Test]
    public void NotStarted() =>
        Approver.Verify(Json(Status(
            [.. RequiredDone()],
            Copier(MigrationCopierRunState.Idle))));

    [Test]
    public void Waiting() =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), Started(MigrationCategoryIds.EventLog, EventLogFrom), Started(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, ArchivedFrom)],
            Copier(MigrationCopierRunState.Idle),
            copyable: RequiredCategories)));

    [Test]
    public void Copying() =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), .. Background(ArchivedInProgress)],
            Copier(MigrationCopierRunState.Running, MigrationCategoryIds.ArchivedAndResolvedFailedMessages, CopierStarted) with { CategoryStartedAt = ArchivedStarted, ProcessedAtCategoryStart = 0 })));

    [Test]
    public void Paused() =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), .. Background(ArchivedPaused)],
            Copier(MigrationCopierRunState.Idle, startedAt: CopierStarted, stoppedAt: OperatorActed.AddSeconds(1)))));

    [Test]
    public void Cancelling() =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), .. Background(ArchivedInProgress)],
            Copier(MigrationCopierRunState.Stopping, MigrationCategoryIds.ArchivedAndResolvedFailedMessages, CopierStarted),
            cancelRequestedAt: OperatorActed)));

    [TestCase(true, "manage")]
    [TestCase(false, "reader")]
    public void Failed(bool errorsVisible, string scenario) =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), .. Background(ArchivedCompleteWithErrors, EventLogHalted)],
            Copier(MigrationCopierRunState.Idle, startedAt: CopierStarted, stoppedAt: ArchivedLastProgress.AddSeconds(3)),
            includeErrors: errorsVisible)), scenario: scenario);

    [TestCase(true, "manage")]
    [TestCase(false, "reader")]
    public void Stopped(bool errorsVisible, string scenario) =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), .. Background(ArchivedStoppedBySourceOutage)],
            Copier(MigrationCopierRunState.Stopped, startedAt: CopierStarted, stoppedAt: SourceWentAway, lastError: ArchivedStoppedBySourceOutage.LastError),
            includeErrors: errorsVisible)), scenario: scenario);

    [Test]
    public void Finished() =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), .. Background(ArchivedAbandoned), FromANewerBuild],
            Copier(MigrationCopierRunState.Idle, startedAt: CopierStarted, stoppedAt: OperatorActed.AddSeconds(2)))));

    [Test]
    public void Acknowledged() =>
        Approver.Verify(Json(Status(
            [.. RequiredDone(), .. Background(ArchivedAbandoned), FromANewerBuild],
            Copier(MigrationCopierRunState.Idle, startedAt: CopierStarted, stoppedAt: OperatorActed.AddSeconds(2)),
            acknowledgedAt: OperatorActed.AddSeconds(3))));

    [Test]
    public async Task AcknowledgeOutcomes()
    {
        using var finished = Acting();
        await SeedMigration(finished, Background(ArchivedAbandoned));

        using var copying = Acting();
        await SeedMigration(copying, Background(ArchivedInProgress));

        using var ravenDb = new MigrationApiHarness(withStore: false, start: OperatorActed);

        var outcomes = new Dictionary<string, Contracts.MigrationActionResponse>
        {
            ["accepted"] = await finished.Api.Acknowledge(),
            ["not_available"] = await copying.Api.Acknowledge(),
            ["not_available_once_acknowledged"] = await finished.Api.Acknowledge(),
            ["not_supported"] = await ravenDb.Api.Acknowledge()
        };

        Approver.Verify(Json(outcomes));
    }

    [Test]
    public async Task ActionOutcomes()
    {
        using var notStarted = Acting();
        await SeedMigration(notStarted);

        using var stillStopping = await Running(ArchivedInProgress);

        using var conflict = Acting();
        await SeedMigration(conflict, Background(ArchivedInProgress));
        conflict.BeforeUpsert = _ => throw new MigrationCheckpointConflictException("Checkpoint ArchivedAndResolvedFailedMessages was saved by another writer.");

        using var ravenDb = new MigrationApiHarness(withStore: false, start: OperatorActed);

        var stopping = stillStopping.Api.Pause(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
        await MigrationApiHarness.WaitUntil(() => stillStopping.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        stillStopping.Clock.Advance(MigrationApi.EngineStopBudget);

        var outcomes = new Dictionary<string, Contracts.MigrationActionResponse>
        {
            ["accepted"] = await notStarted.Api.Start(MigrationCategoryIds.EventLog, null),
            ["not_available"] = await notStarted.Api.Pause(MigrationCategoryIds.ArchivedAndResolvedFailedMessages),
            ["invalid_copies_from"] = await notStarted.Api.Start(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)),
            ["no_such_category"] = await notStarted.Api.Start("RetryBatchHistory", null),
            ["copy_still_stopping"] = await stopping.WaitAsync(Patience),
            ["checkpoint_conflict"] = await conflict.Api.Pause(MigrationCategoryIds.ArchivedAndResolvedFailedMessages),
            ["not_supported"] = await ravenDb.Api.Cancel()
        };

        Approver.Verify(Json(outcomes));
    }

    [Test]
    public async Task CopiesFromOutcomes()
    {
        using var copying = await Running(ArchivedInProgress);

        using var unchanged = Acting();
        await SeedMigration(unchanged, Background(ArchivedInProgress));

        using var invalid = Acting();
        await SeedMigration(invalid, Background(ArchivedInProgress));

        using var notStarted = Acting();
        await SeedMigration(notStarted, UnresolvedDone, GroupCommentsDone, ArchivedInProgress);

        using var finished = Acting();
        await SeedMigration(finished, Background(ArchivedAbandoned));

        using var cancelling = Acting();
        await SeedMigration(cancelling, Background(ArchivedInProgress));
        await cancelling.Readiness.RecordCancelRequested();

        using var abandoned = Acting();
        await SeedMigration(abandoned, Background(ArchivedAbandoned, EventLogInProgress));

        using var failed = Acting();
        await SeedMigration(failed, Background(ArchivedInProgress, EventLogHalted));

        using var stillStopping = await Running(ArchivedInProgress);

        using var conflict = Acting();
        await SeedMigration(conflict, Background(ArchivedInProgress));
        conflict.BeforeUpsert = _ => throw new MigrationCheckpointConflictException("Checkpoint ArchivedAndResolvedFailedMessages was saved by another writer.");

        using var ravenDb = new MigrationApiHarness(withStore: false, start: OperatorActed);

        var changing = copying.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, Later);
        await MigrationApiHarness.WaitUntil(() => copying.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        copying.Coordinator.EngineStopped();

        var stopping = stillStopping.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, Later);
        await MigrationApiHarness.WaitUntil(() => stillStopping.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopping);
        stillStopping.Clock.Advance(MigrationApi.EngineStopBudget);

        var outcomes = new Dictionary<string, Contracts.MigrationCopiesFromResponse>
        {
            ["changed"] = await changing.WaitAsync(Patience),
            ["unchanged"] = await unchanged.Api.ChangeCopiesFrom(MigrationCategoryIds.EventLog, EventLogFrom),
            ["invalid_copies_from"] = await invalid.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)),
            ["no_such_category"] = await invalid.Api.ChangeCopiesFrom(MigrationCategoryIds.KnownEndpoints, Later),
            ["copy_finished"] = await finished.Api.ChangeCopiesFrom(MigrationCategoryIds.EventLog, Later),
            ["copy_cancelling"] = await cancelling.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, Later),
            ["category_not_started"] = await notStarted.Api.ChangeCopiesFrom(MigrationCategoryIds.EventLog, Later),
            ["category_abandoned"] = await abandoned.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, Later),
            ["category_failed"] = await failed.Api.ChangeCopiesFrom(MigrationCategoryIds.EventLog, Later),
            ["copy_still_stopping"] = await stopping.WaitAsync(Patience),
            ["checkpoint_conflict"] = await conflict.Api.ChangeCopiesFrom(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, Later),
            ["not_supported"] = await ravenDb.Api.ChangeCopiesFrom(MigrationCategoryIds.EventLog, Later)
        };

        Approver.Verify(Json(outcomes));
    }

    static string Json<T>(T value) => JsonSerializer.Serialize(value, Indented);

    static Contracts.MigrationStatus Status(
        IReadOnlyList<MigrationCheckpoint> rows,
        MigrationCopierSnapshot copier,
        DateTime? hostOpenedAt = null,
        DateTime? cancelRequestedAt = null,
        IReadOnlyCollection<string>? copyable = null,
        bool includeErrors = true,
        DateTime? acknowledgedAt = null) =>
        MigrationStatusProjection.Build(rows, hostOpenedAt ?? (rows.Count == 0 ? null : HostOpened), cancelRequestedAt, copier, copyable ?? EveryCategory, Retention, OperatorActed, includeErrors, acknowledgedAt);

    static TimeSpan? Retention(string categoryId) =>
        MigrationCopiesFromRules.RetentionFor(categoryId, MigrationApiHarness.Settings.EventsRetentionPeriod, MigrationApiHarness.Settings.ErrorRetentionPeriod);

    static MigrationCopierSnapshot Copier(MigrationCopierRunState runState, string? currentCategoryId = null, DateTime? startedAt = null, DateTime? stoppedAt = null, string? lastError = null) =>
        new(runState, currentCategoryId, startedAt, stoppedAt, lastError);

    static MigrationApiHarness Acting(IReadOnlyCollection<string>? sourceSupports = null) => new(sourceSupports: sourceSupports, start: OperatorActed);

    static async Task<MigrationApiHarness> Running(MigrationCheckpoint archivedRow)
    {
        var harness = new MigrationApiHarness(start: CopierStarted);
        await SeedMigration(harness, Background(archivedRow));
        harness.Coordinator.BeginRun(CancellationToken.None);
        harness.Clock.SetUtcNow(new DateTimeOffset(ArchivedStarted));
        harness.Coordinator.Report(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, 0);
        harness.Clock.SetUtcNow(new DateTimeOffset(OperatorActed));
        return harness;
    }

    static async Task SeedMigration(MigrationApiHarness harness, params MigrationCheckpoint[] optionalRows)
    {
        harness.Readiness.HostOpenedMarker = HostOpened;

        foreach (var row in RequiredDone().Concat(optionalRows))
        {
            await harness.Store.Upsert(row with { Version = 0 });
        }
    }

    /// <summary>
    /// The four optional rows of a migration ServicePulse started every category of: the two that read forward are done,
    /// and the event log is done unless another row is given.
    /// </summary>
    static MigrationCheckpoint[] Background(MigrationCheckpoint archivedRow, MigrationCheckpoint? eventLogRow = null) =>
        [UnresolvedDone, GroupCommentsDone, eventLogRow ?? EventLogDone, archivedRow];

    static IEnumerable<MigrationCheckpoint> RequiredDone()
    {
        (string Id, long Copied, long Skipped)[] copies =
        [
            (MigrationCategoryIds.KnownEndpoints, 42, 0),
            (MigrationCategoryIds.EndpointSettings, 42, 0),
            (MigrationCategoryIds.MessageRedirects, 3, 0),
            (MigrationCategoryIds.Subscriptions, 17, 0),
            (MigrationCategoryIds.NotificationSettings, 1, 0),
            (MigrationCategoryIds.TrialEndDate, 1, 0),
            (MigrationCategoryIds.RetryOperations, 128, 0),
            (MigrationCategoryIds.LicensingEndpoints, 42, 0),
            (MigrationCategoryIds.LicensingThroughput, 61320, 0),
            (MigrationCategoryIds.LicensingReportMasks, 2, 0),
            (MigrationCategoryIds.LicensedEndpointDetails, 42, 0),
            (MigrationCategoryIds.RecentAndRetriedFailedMessages, 812, 12),
            (MigrationCategoryIds.PendingIntegrationEvents, 6, 0),
            (MigrationCategoryIds.CustomChecks, 9, 0),
            (MigrationCategoryIds.FailedErrorImports, 0, 0)
        ];

        var startedAt = RequiredCopyStarted;

        foreach (var (id, copied, skipped) in copies)
        {
            var settledAt = startedAt.AddSeconds(Math.Max(1, copied / 50));

            yield return new MigrationCheckpoint(
                id,
                MigrationCategoryState.Complete,
                copied == 0 ? null : $"{id}/{copied}",
                copied,
                skipped,
                null,
                skipped == 0 ? null : new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.BlankGroupComment] = skipped },
                startedAt,
                settledAt,
                settledAt,
                null,
                Version: 2 + (copied / 1000));

            startedAt = settledAt.AddSeconds(1);
        }
    }

    static MigrationCheckpoint Started(string categoryId, DateTime? copiesFrom) =>
        MigrationOperatorCommands.StartRow(categoryId, CategoriesStarted, copiesFrom) with { Version = 1 };

    static MigrationCheckpoint UnresolvedDone => Started(MigrationCategoryIds.UnresolvedFailedMessages, null) with
    {
        State = MigrationCategoryState.Complete,
        Cursor = "FailedMessages/3410",
        CopiedCount = 3410,
        LastProgressAt = UnresolvedSettled,
        SettledAt = UnresolvedSettled,
        Version = 9
    };

    static MigrationCheckpoint GroupCommentsDone => Started(MigrationCategoryIds.GroupComments, null) with
    {
        State = MigrationCategoryState.Complete,
        Cursor = "GroupComments/5",
        CopiedCount = 5,
        LastProgressAt = GroupCommentsSettled,
        SettledAt = GroupCommentsSettled,
        Version = 3
    };

    static MigrationCheckpoint EventLogDone => Started(MigrationCategoryIds.EventLog, EventLogFrom) with
    {
        State = MigrationCategoryState.Complete,
        Cursor = "2026-11-04T00:00:20.0000000Z EventLogItems/120012",
        CopiedCount = 120000,
        SkippedCount = 12,
        SourceTotal = 120400,
        SkipReasons = new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.BlankGroupComment] = 12 },
        LastProgressAt = EventLogSettled,
        SettledAt = EventLogSettled,
        Version = 61
    };

    static MigrationCheckpoint ArchivedInProgress => Started(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, ArchivedFrom) with
    {
        State = MigrationCategoryState.InProgress,
        Cursor = "2026-11-15T09:27:51.0000000Z FailedMessages/64283",
        CopiedCount = 64233,
        SourceTotal = 1900000,
        LastProgressAt = ArchivedLastProgress,
        AlreadyPresentCount = 50,
        Version = 14
    };

    static MigrationCheckpoint ArchivedPaused => ArchivedInProgress with
    {
        State = MigrationCategoryState.Paused,
        Version = 15
    };

    static MigrationCheckpoint ArchivedStoppedBySourceOutage => ArchivedInProgress with
    {
        LastError = "HttpRequestException at cursor 2026-11-15T09:27:51.0000000Z FailedMessages/64283: Connection refused (raven.example.local:8080). It stays copying and the next start resumes it from the cursor.",
        Version = 15
    };

    static MigrationCheckpoint ArchivedAbandoned => ArchivedInProgress with
    {
        State = MigrationCategoryState.Abandoned,
        SettledAt = OperatorActed.AddSeconds(2),
        Version = 15
    };

    static MigrationCheckpoint EventLogInProgress => EventLogDone with
    {
        State = MigrationCategoryState.InProgress,
        Cursor = "2026-11-12T16:48:05.0000000Z EventLogItems/61004",
        CopiedCount = 61000,
        SkippedCount = 4,
        SkipReasons = new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.BlankGroupComment] = 4 },
        LastProgressAt = ArchivedLastProgress,
        SettledAt = null,
        Version = 31
    };

    static MigrationCheckpoint EventLogHalted => Started(MigrationCategoryIds.EventLog, EventLogFrom) with
    {
        State = MigrationCategoryState.Halted,
        Cursor = "2026-11-17T16:21:48.0000000Z EventLogItems/2000",
        CopiedCount = 1840,
        SkippedCount = 160,
        SourceTotal = 118000,
        SkipReasons = new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.RequiredValueMissing] = 160 },
        LastProgressAt = CopierStarted.AddMinutes(2),
        SettledAt = CopierStarted.AddMinutes(2),
        LastError = "Halted: 160 of 2000 rows skipped in this run exceeds the configured threshold of 5% and 100 rows.",
        Version = 6
    };

    static MigrationCheckpoint ArchivedCompleteWithErrors => Started(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, ArchivedFrom) with
    {
        State = MigrationCategoryState.CompleteWithErrors,
        Cursor = "2026-11-08T00:15:02.0000000Z FailedMessages/1900016",
        CopiedCount = 1899950,
        SkippedCount = 16,
        SourceTotal = 1900016,
        SkipReasons = new Dictionary<MigrationSkipReason, long>
        {
            [MigrationSkipReason.RequiredValueMissing] = 10,
            [MigrationSkipReason.BodyUnreadable] = 3,
            [MigrationSkipReason.BlankGroupComment] = 3
        },
        LastProgressAt = ArchivedLastProgress,
        SettledAt = ArchivedLastProgress.AddSeconds(2),
        AlreadyPresentCount = 50,
        Version = 402
    };

    static MigrationCheckpoint FromANewerBuild => new(
        "RetryBatchHistory",
        MigrationCategoryState.Complete,
        "RetryBatches/77",
        77,
        0,
        null,
        null,
        OperatorActed.AddHours(1),
        OperatorActed.AddHours(1).AddSeconds(4),
        OperatorActed.AddHours(1).AddSeconds(4),
        null,
        Version: 2);
}
