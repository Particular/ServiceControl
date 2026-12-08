#nullable enable
namespace ServiceControl.Infrastructure.Api;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Api;
using ServiceControl.Infrastructure.DomainEvents;
using ServiceControl.Migration;
using ServiceControl.Migration.Api;
using ServiceControl.Persistence.DataMigration;
using Contracts = ServiceControl.Api.Contracts;

/// <summary>
/// The migration status and the actions on the background copy. The checkpoint store, the target and the readiness are
/// resolved optionally per call, because the RavenDB persister registers none of them: without them the status is phase
/// none and every action is not supported. Every action holds the coordinator's rows gate, which the copier also takes
/// for its decisions at the start and the end of a run, so two clients cannot interleave their actions and an action
/// never lands between the copier's read of the rows and its decision. An action that writes a row stops the running
/// copy first, so the copier is the only writer while a run is active, and wakes the copier afterwards; the checkpoint
/// Version still guards against a second process on the same database.
/// </summary>
sealed class MigrationApi(IServiceProvider services, Settings settings, IMigrationSourceFactory sourceFactory, MigrationCopierCoordinator coordinator, IDomainEvents domainEvents, TimeProvider timeProvider, ILogger<MigrationApi> logger) : IMigrationApi
{
    public const string NotSupportedReason = "The currently configured storage has no migration checkpoint store, so there is no background copy to control.";

    /// <summary>How long an action waits for a running copy to stop before it gives up and changes nothing.</summary>
    public static readonly TimeSpan EngineStopBudget = TimeSpan.FromSeconds(30);

    volatile IReadOnlyCollection<string>? copyableCategoryIds;

    public async Task<Contracts.MigrationStatus> GetStatus(bool includeErrors, CancellationToken cancellationToken = default)
    {
        var store = services.GetService<IMigrationCheckpointStore>();
        if (store is null)
        {
            return MigrationStatusProjection.Build([], null, null, coordinator.Snapshot, [], RetentionFor, Now, includeErrors);
        }

        return Project(await Observe(store, services.GetService<IMigrationTargetReadiness>(), cancellationToken), includeErrors);
    }

    public Task<Contracts.MigrationActionResponse> Start(string categoryId, DateTime? copiesFrom, CancellationToken cancellationToken = default) =>
        ActOnCategory(categoryId, MigrationCopyAction.Start, (category, observed) => StartRefusal(category, copiesFrom, observed), (context, token) => StartNow(context, copiesFrom, token), cancellationToken);

    public Task<Contracts.MigrationActionResponse> Pause(string categoryId, CancellationToken cancellationToken = default) =>
        ActOnCategory(categoryId, MigrationCopyAction.Pause, null, PauseNow, cancellationToken);

    public Task<Contracts.MigrationActionResponse> Resume(string categoryId, CancellationToken cancellationToken = default) =>
        ActOnCategory(categoryId, MigrationCopyAction.Resume, null, ResumeNow, cancellationToken);

    public Task<Contracts.MigrationActionResponse> Retry(string categoryId, CancellationToken cancellationToken = default) =>
        ActOnCategory(categoryId, MigrationCopyAction.Retry, null, RetryNow, cancellationToken);

    public Task<Contracts.MigrationActionResponse> Abandon(string categoryId, CancellationToken cancellationToken = default) =>
        ActOnCategory(categoryId, MigrationCopyAction.Abandon, null, AbandonNow, cancellationToken);

    public async Task<Contracts.MigrationActionResponse> Cancel(CancellationToken cancellationToken = default)
    {
        var store = services.GetService<IMigrationCheckpointStore>();
        var readiness = services.GetService<IMigrationTargetReadiness>();

        if (store is null || readiness is null)
        {
            return new Contracts.MigrationActionResponse { Outcome = Contracts.MigrationActionOutcome.NotSupported, Reason = NotSupportedReason };
        }

        using var hold = await coordinator.Exclusive(cancellationToken);
        var observed = await Observe(store, readiness, cancellationToken);

        if (!MigrationCheckpointRules.AvailableActions(observed.Phase, CopierStopped).Contains(MigrationCopyAction.Cancel))
        {
            return Refused(Contracts.MigrationActionOutcome.NotAvailable, CancelNotAvailableReason(observed.Phase), observed);
        }

        await readiness.RecordCancelRequested(cancellationToken);
        await coordinator.StopRun(TimeSpan.Zero, CancellationToken.None);
        coordinator.SignalResume();

        return Accepted(await Fresh(store, readiness, CancellationToken.None));
    }

    public async Task<Contracts.MigrationActionResponse> Acknowledge(CancellationToken cancellationToken = default)
    {
        var store = services.GetService<IMigrationCheckpointStore>();
        var readiness = services.GetService<IMigrationTargetReadiness>();

        if (store is null || readiness is null)
        {
            return new Contracts.MigrationActionResponse { Outcome = Contracts.MigrationActionOutcome.NotSupported, Reason = NotSupportedReason };
        }

        using var hold = await coordinator.Exclusive(cancellationToken);
        var observed = await Observe(store, readiness, cancellationToken);

        if (!MigrationCheckpointRules.AvailableActions(observed.Phase, CopierStopped).Contains(MigrationCopyAction.Acknowledge))
        {
            return Refused(Contracts.MigrationActionOutcome.NotAvailable, AcknowledgeNotAvailableReason(observed.Phase), observed);
        }

        await readiness.RecordAcknowledged(CancellationToken.None);
        await Raise(new MigrationAcknowledged { AcknowledgedAt = Now }, CancellationToken.None);

        return Accepted(await Fresh(store, readiness, CancellationToken.None));
    }

    public async Task<Contracts.MigrationCopiesFromResponse> ChangeCopiesFrom(string categoryId, DateTime? copiesFrom, CancellationToken cancellationToken = default)
    {
        var store = services.GetService<IMigrationCheckpointStore>();
        var readiness = services.GetService<IMigrationTargetReadiness>();

        if (store is null || readiness is null)
        {
            return new Contracts.MigrationCopiesFromResponse { Outcome = Contracts.MigrationCopiesFromOutcome.NotSupported, Reason = NotSupportedReason };
        }

        using var hold = await coordinator.Exclusive(cancellationToken);
        var observed = await Observe(store, readiness, cancellationToken);

        if (copiesFrom is { Kind: DateTimeKind.Unspecified })
        {
            return CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome.InvalidCopiesFrom, MigrationCopiesFromRules.NotUtcReason, observed);
        }

        var requested = MigrationCopiesFromRules.Normalize(copiesFrom);

        if (Judge(categoryId, requested, observed) is { } answer)
        {
            return answer;
        }

        var stopped = false;
        var attempted = false;

        try
        {
            if (coordinator.Snapshot.RunState is MigrationCopierRunState.Running or MigrationCopierRunState.Stopping)
            {
                stopped = true;

                if (!await coordinator.StopRun(EngineStopBudget, cancellationToken))
                {
                    return CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome.CopyStillStopping, CopyStillStoppingReason("the date was not changed"), await Observe(store, readiness, CancellationToken.None));
                }

                observed = await Observe(store, readiness, CancellationToken.None);

                if (Judge(categoryId, requested, observed) is { } late)
                {
                    return late;
                }
            }

            var before = observed.Row(categoryId)!;
            MigrationCheckpoint after;
            attempted = true;

            try
            {
                var moved = MigrationOperatorCommands.MoveCopiesFromRow(before, requested, Now);
                after = await store.Upsert(MigrationOperatorCommands.ReadsAgain(moved) ? await WithTotal(MigrationCategoryRegistry.Find(categoryId)!, moved, cancellationToken) : moved, CancellationToken.None);
            }
            catch (MigrationCheckpointConflictException)
            {
                var current = await store.Read(categoryId, CancellationToken.None);

                if (current is null || MigrationCheckpointRules.CopiesFromOf(current) != requested)
                {
                    return CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome.CheckpointConflict, ConflictReason(categoryId, "the date was not changed"), await Observe(store, readiness, CancellationToken.None));
                }

                after = current;
            }

            await Raise(new MigrationCopiesFromChanged
            {
                ChangedAt = Now,
                CategoryId = categoryId,
                PreviousCopiesFrom = MigrationCheckpointRules.CopiesFromOf(before),
                CopiesFrom = MigrationCheckpointRules.CopiesFromOf(after),
                Reopened = before.State == MigrationCategoryState.Complete && after.State == MigrationCategoryState.InProgress,
                WaitsForRetry = after.State.IsFailed()
            }, CancellationToken.None);

            return new Contracts.MigrationCopiesFromResponse { Outcome = Contracts.MigrationCopiesFromOutcome.Changed, Status = await Fresh(store, readiness, CancellationToken.None) };
        }
        finally
        {
            if (stopped || attempted)
            {
                coordinator.SignalResume();
            }
        }
    }

    /// <summary>
    /// The shared path of every action on one category: refuse what the rules do not offer, stop the running copy, ask the
    /// rules again on what the stopped run left, then write. The copier is woken whenever a run was stopped or a write was
    /// tried, so a refusal after the stop never leaves the copy stopped.
    /// </summary>
    async Task<Contracts.MigrationActionResponse> ActOnCategory(
        string categoryId,
        MigrationCopyAction action,
        Func<MigrationCategory, Observation, string?>? validate,
        Func<Context, CancellationToken, Task<Contracts.MigrationActionResponse>> write,
        CancellationToken cancellationToken)
    {
        var store = services.GetService<IMigrationCheckpointStore>();
        var readiness = services.GetService<IMigrationTargetReadiness>();

        if (store is null || readiness is null)
        {
            return new Contracts.MigrationActionResponse { Outcome = Contracts.MigrationActionOutcome.NotSupported, Reason = NotSupportedReason };
        }

        using var hold = await coordinator.Exclusive(cancellationToken);
        var observed = await Observe(store, readiness, cancellationToken);

        if (MigrationCategoryRegistry.Find(categoryId) is not { } category)
        {
            return Refused(Contracts.MigrationActionOutcome.NoSuchCategory, $"This build does not know a category named {categoryId}.", observed);
        }

        if (NotAvailable(category, action, observed) is { } refusal)
        {
            return refusal;
        }

        if (validate?.Invoke(category, observed) is { } invalid)
        {
            return Refused(Contracts.MigrationActionOutcome.InvalidCopiesFrom, invalid, observed);
        }

        var stopped = false;
        var attempted = false;

        try
        {
            if (coordinator.Snapshot.RunState is MigrationCopierRunState.Running or MigrationCopierRunState.Stopping)
            {
                stopped = true;

                if (!await coordinator.StopRun(EngineStopBudget, cancellationToken))
                {
                    return Refused(Contracts.MigrationActionOutcome.CopyStillStopping, CopyStillStoppingReason("nothing was changed"), await Observe(store, readiness, CancellationToken.None));
                }

                observed = await Observe(store, readiness, CancellationToken.None);

                if (NotAvailable(category, action, observed) is { } late)
                {
                    return late;
                }
            }

            attempted = true;

            try
            {
                return await write(new Context(store, readiness, category, observed), CancellationToken.None);
            }
            catch (MigrationCheckpointConflictException)
            {
                return Refused(Contracts.MigrationActionOutcome.CheckpointConflict, ConflictReason(categoryId, "nothing was changed"), await Observe(store, readiness, CancellationToken.None));
            }
        }
        finally
        {
            if (stopped || attempted)
            {
                coordinator.SignalResume();
            }
        }
    }

    async Task<Contracts.MigrationActionResponse> StartNow(Context context, DateTime? copiesFrom, CancellationToken cancellationToken)
    {
        var (store, readiness, category, observed) = context;
        var now = Now;
        var date = category.HasWindow
            ? MigrationCopiesFromRules.Normalize(copiesFrom) ?? MigrationCopiesFromRules.Earliest(RetentionFor(category.Id), now, MigrationCopiesFromRules.Latest(observed.HostOpenedAt))
            : null;
        var started = await store.Upsert(await WithTotal(category, MigrationOperatorCommands.StartRow(category.Id, now, date), cancellationToken), cancellationToken);

        await Raise(new MigrationCategoryStarted { StartedAt = now, CategoryId = category.Id, CopiesFrom = MigrationCheckpointRules.CopiesFromOf(started) }, cancellationToken);

        return Accepted(await Fresh(store, readiness, cancellationToken));
    }

    async Task<Contracts.MigrationActionResponse> PauseNow(Context context, CancellationToken cancellationToken)
    {
        var (store, readiness, category, observed) = context;
        await store.Upsert(MigrationOperatorCommands.PauseRow(observed.Row(category.Id)!), cancellationToken);
        await Raise(new MigrationCategoryPaused { PausedAt = Now, CategoryId = category.Id }, cancellationToken);

        return Accepted(await Fresh(store, readiness, cancellationToken));
    }

    async Task<Contracts.MigrationActionResponse> ResumeNow(Context context, CancellationToken cancellationToken)
    {
        var (store, readiness, category, observed) = context;
        var row = observed.Row(category.Id)!;

        if (row.State == MigrationCategoryState.Paused)
        {
            await store.Upsert(MigrationOperatorCommands.ResumeRow(row), cancellationToken);
        }

        await Raise(new MigrationCategoryResumed { ResumedAt = Now, CategoryId = category.Id }, cancellationToken);

        return Accepted(await Fresh(store, readiness, cancellationToken));
    }

    async Task<Contracts.MigrationActionResponse> RetryNow(Context context, CancellationToken cancellationToken)
    {
        var (store, readiness, category, _) = context;
        await MigrationOperatorCommands.ApplyRetry(store, services.GetRequiredService<IMigrationTarget>(), category.Id, cancellationToken);
        await Raise(new MigrationCategoryRetried { RetriedAt = Now, CategoryId = category.Id }, cancellationToken);

        return Accepted(await Fresh(store, readiness, cancellationToken));
    }

    async Task<Contracts.MigrationActionResponse> AbandonNow(Context context, CancellationToken cancellationToken)
    {
        var (store, readiness, category, _) = context;
        var now = Now;
        var abandoned = await MigrationOperatorCommands.ApplyAbandon(store, category.Id, now, logger, cancellationToken);

        await Raise(new MigrationCategoryAbandoned
        {
            AbandonedAt = now,
            CategoryId = category.Id,
            AbandonedCategoryIds = [.. abandoned.Select(row => row.CategoryId)],
            CopiedCount = abandoned.Sum(row => row.CopiedCount),
            SkippedCount = abandoned.Sum(row => row.SkippedCount)
        }, cancellationToken);

        return Accepted(await Fresh(store, readiness, cancellationToken));
    }

    Contracts.MigrationActionResponse? NotAvailable(MigrationCategory category, MigrationCopyAction action, Observation observed)
    {
        var row = observed.Row(category.Id);
        var copyable = observed.CopyableCategoryIds.Contains(category.Id);

        if (MigrationCheckpointRules.CategoryActions(category, row, observed.Phase, copyable, CopierStopped).Contains(action))
        {
            return null;
        }

        var verb = MigrationStatusProjection.Action(action).ToString().ToLowerInvariant();
        var reason = (category.Kind, observed.Phase, row) switch
        {
            (MigrationCategoryKind.Required, _, _) => $"{category.Id} is copied before ServiceControl opens, so there is nothing to {verb} from here.",
            (_, MigrationCopyPhase.None, _) => $"No checkpoint row exists, so there is no data migration to {verb}.",
            (_, MigrationCopyPhase.Cancelling, _) => $"The background copy is being cancelled, so there is nothing to {verb}.",
            (_, _, null) when action == MigrationCopyAction.Start => $"This build cannot copy {category.Id}, so it cannot start.",
            (_, _, null) => $"{category.Id} has not started, so there is nothing to {verb}.",
            (_, _, { } checkpoint) when action == MigrationCopyAction.Retry && checkpoint.State.IsFailed() =>
                $"{category.Id} cannot be retried, because its copied rows cannot be told from live ones once ServiceControl has opened on SQL. Abandon it to keep what was copied.",
            (_, _, { } checkpoint) => $"{category.Id} is {MigrationCheckpointRules.OperatorState(checkpoint)}, so {verb} is not available."
        };

        return Refused(Contracts.MigrationActionOutcome.NotAvailable, reason, observed);
    }

    /// <summary>
    /// Why a start cannot take the requested date, or null when it can: a category without a window takes no date, and a
    /// windowed one takes a UTC date within its range. No date starts a windowed category from the earliest date it accepts.
    /// </summary>
    string? StartRefusal(MigrationCategory category, DateTime? copiesFrom, Observation observed)
    {
        if (copiesFrom is null)
        {
            return null;
        }

        if (!category.HasWindow)
        {
            return $"{category.Id} copies every row, so it takes no date.";
        }

        if (copiesFrom is { Kind: DateTimeKind.Unspecified })
        {
            return MigrationCopiesFromRules.NotUtcReason;
        }

        return MigrationCopiesFromRules.Refusal(category.Id, MigrationCopiesFromRules.Normalize(copiesFrom), RetentionFor(category.Id), observed.HostOpenedAt, Now);
    }

    /// <summary>
    /// The answer to a date change that the rows decide before anything is written, or null when the change goes ahead.
    /// The checks run in a fixed order, so every request gets one answer: the category, the phase and row locks, an
    /// unchanged lower bound, then the range. An unchanged bound comes before the range, so a stored date that drifted
    /// below the earliest date is still unchanged when it is sent back.
    /// </summary>
    Contracts.MigrationCopiesFromResponse? Judge(string categoryId, DateTime? requested, Observation observed)
    {
        if (MigrationCategoryRegistry.Find(categoryId) is not { HasWindow: true })
        {
            return CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome.NoSuchCategory, $"{categoryId} does not copy from a date, so it has no date to change.", observed);
        }

        var row = observed.Row(categoryId);

        if (MigrationCopiesFromRules.Lock(observed.Phase, row) is { } locked)
        {
            var (outcome, reason) = locked switch
            {
                MigrationCopiesFromLock.CopyFinished => (Contracts.MigrationCopiesFromOutcome.CopyFinished, "The background copy is finished, so its dates can no longer change."),
                MigrationCopiesFromLock.CopyCancelling => (Contracts.MigrationCopiesFromOutcome.CopyCancelling, "The background copy is being cancelled, so its dates can no longer change."),
                MigrationCopiesFromLock.CategoryNotStarted => (Contracts.MigrationCopiesFromOutcome.CategoryNotStarted, $"{categoryId} has not started. Choose its date when you start it."),
                MigrationCopiesFromLock.CategoryAbandoned => (Contracts.MigrationCopiesFromOutcome.CategoryAbandoned, $"{categoryId} is abandoned, so nothing copies it again and its date can no longer change."),
                MigrationCopiesFromLock.CategoryFailed => (Contracts.MigrationCopiesFromOutcome.CategoryFailed, $"{categoryId} is Failed and cannot be retried, so a new date would never take effect. Abandon it to keep what was copied."),
                _ => throw new ArgumentOutOfRangeException(nameof(observed), locked, "This build has no answer for that lock.")
            };

            return CopiesFromAnswer(outcome, reason, observed);
        }

        if (MigrationCopiesFromRules.IsUnchanged(row!, requested))
        {
            return CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome.Unchanged, null, observed);
        }

        if (MigrationCopiesFromRules.Refusal(categoryId, requested, RetentionFor(categoryId), observed.HostOpenedAt, Now) is { } refusal)
        {
            return CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome.InvalidCopiesFrom, refusal, observed);
        }

        return requested > row!.StartedAt
            ? CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome.InvalidCopiesFrom, $"{categoryId} started at {row.StartedAt:yyyy-MM-dd'T'HH:mm:ss'Z'}, so it cannot copy from a later date.", observed)
            : null;
    }

    async Task<Observation> Observe(IMigrationCheckpointStore store, IMigrationTargetReadiness? readiness, CancellationToken cancellationToken)
    {
        var checkpoints = await store.ReadAll(cancellationToken);
        var hostOpenedAt = readiness is null ? null : await readiness.HostOpenedAt(cancellationToken);
        var cancelRequestedAt = readiness is null ? null : await readiness.CancelRequestedAt(cancellationToken);
        var acknowledgedAt = readiness is null ? null : await readiness.AcknowledgedAt(cancellationToken);
        var copyable = checkpoints.Count == 0 ? [] : await CopyableCategoryIds(cancellationToken);

        return new Observation(checkpoints, hostOpenedAt, cancelRequestedAt, copyable, acknowledgedAt);
    }

    async Task<Contracts.MigrationStatus> Fresh(IMigrationCheckpointStore store, IMigrationTargetReadiness readiness, CancellationToken cancellationToken) =>
        Project(await Observe(store, readiness, cancellationToken), includeErrors: true);

    Contracts.MigrationStatus Project(Observation observed, bool includeErrors) =>
        MigrationStatusProjection.Build(observed.Checkpoints, observed.HostOpenedAt, observed.CancelRequestedAt, coordinator.Snapshot, observed.CopyableCategoryIds, RetentionFor, Now, includeErrors, observed.AcknowledgedAt);

    Contracts.MigrationActionResponse Refused(Contracts.MigrationActionOutcome outcome, string reason, Observation observed) =>
        new() { Outcome = outcome, Reason = reason, Status = Project(observed, includeErrors: true) };

    Contracts.MigrationCopiesFromResponse CopiesFromAnswer(Contracts.MigrationCopiesFromOutcome outcome, string? reason, Observation observed) =>
        new() { Outcome = outcome, Reason = reason, Status = Project(observed, includeErrors: true) };

    TimeSpan? RetentionFor(string categoryId) => MigrationCopiesFromRules.RetentionFor(categoryId, settings.EventsRetentionPeriod, settings.ErrorRetentionPeriod);

    static string CopyStillStoppingReason(string consequence) =>
        $"The background copy did not stop within {EngineStopBudget.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds, so {consequence}. Try again.";

    static string ConflictReason(string categoryId, string consequence) =>
        $"Another writer saved the checkpoint of {categoryId} first, so {consequence}. Only one ServiceControl main instance may run against this database.";

    static string CancelNotAvailableReason(MigrationCopyPhase phase) => phase switch
    {
        MigrationCopyPhase.None => "No checkpoint row exists, so there is no background copy to cancel.",
        MigrationCopyPhase.Finished => "Every optional category is finished, so there is nothing to cancel.",
        MigrationCopyPhase.Cancelling => "The background copy is already being cancelled.",
        MigrationCopyPhase.NotStarted or MigrationCopyPhase.Waiting or MigrationCopyPhase.Copying or MigrationCopyPhase.Paused or MigrationCopyPhase.Failed =>
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "That phase allows a cancel."),
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, "This build has no answer for that phase.")
    };

    static string AcknowledgeNotAvailableReason(MigrationCopyPhase phase) => phase switch
    {
        MigrationCopyPhase.None => "No finished data migration is waiting to be acknowledged.",
        MigrationCopyPhase.NotStarted or MigrationCopyPhase.Waiting or MigrationCopyPhase.Copying or MigrationCopyPhase.Paused or MigrationCopyPhase.Failed or MigrationCopyPhase.Cancelling =>
            "The background copy is not finished, so there is nothing to acknowledge yet.",
        MigrationCopyPhase.Finished => throw new ArgumentOutOfRangeException(nameof(phase), phase, "That phase allows an acknowledge."),
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, "This build has no answer for that phase.")
    };

    static Contracts.MigrationActionResponse Accepted(Contracts.MigrationStatus status) =>
        new() { Outcome = Contracts.MigrationActionOutcome.Accepted, Status = status };

    async Task Raise<T>(T domainEvent, CancellationToken cancellationToken) where T : IDomainEvent
    {
        try
        {
            await domainEvents.Raise(domainEvent, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The {DomainEvent} event could not be raised. The action it reports has already taken effect.", typeof(T).Name);
        }
    }

    async Task<MigrationCheckpoint> WithTotal(MigrationCategory category, MigrationCheckpoint row, CancellationToken cancellationToken)
    {
        await using var source = sourceFactory.CreateSource(Settings.SettingsRootNamespace);
        return await new MigrationTotalEstimator(source, logger).WithTotal(category, row, cancellationToken);
    }

    DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    bool CopierStopped => coordinator.Snapshot.RunState == MigrationCopierRunState.Stopped;

    // Static per process, as the registry is, so it is computed once and kept; two first callers computing it at the same time get the same answer.
    // The source is created and disposed without being opened, which on RavenDB touches no server: the supported ids are known before Open.
    async Task<IReadOnlyCollection<string>> CopyableCategoryIds(CancellationToken cancellationToken)
    {
        if (copyableCategoryIds is { } known)
        {
            return known;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (services.GetService<IMigrationTarget>() is not { } target)
        {
            return copyableCategoryIds = [];
        }

        await using var source = sourceFactory.CreateSource(Settings.SettingsRootNamespace);
        return copyableCategoryIds = MigrationStartup.CopyableCategoryIds(source.SupportedCategoryIds, target.SupportedCategoryIds);
    }

    sealed record Context(IMigrationCheckpointStore Store, IMigrationTargetReadiness Readiness, MigrationCategory Category, Observation Observed);

    sealed record Observation(IReadOnlyList<MigrationCheckpoint> Checkpoints, DateTime? HostOpenedAt, DateTime? CancelRequestedAt, IReadOnlyCollection<string> CopyableCategoryIds, DateTime? AcknowledgedAt)
    {
        public MigrationCopyPhase Phase => MigrationCheckpointRules.Phase(Checkpoints, CancelRequestedAt, CopyableCategoryIds, AcknowledgedAt);

        public MigrationCheckpoint? Row(string categoryId) => Checkpoints.FirstOrDefault(checkpoint => checkpoint.CategoryId == categoryId);
    }
}
