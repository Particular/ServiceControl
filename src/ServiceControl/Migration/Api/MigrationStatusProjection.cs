#nullable enable
namespace ServiceControl.Migration.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ServiceControl.Persistence.DataMigration;
using Contracts = ServiceControl.Api.Contracts;

/// <summary>
/// Maps the checkpoint rows, the cancel marker and the copier's snapshot onto the status contract. The phase, the actions
/// and every per-category field come from the shared rules, so the API and the copier cannot disagree. The actions also
/// depend on whether the copier stopped, the copy range on the retention settings, on when a host first opened on SQL and
/// on the clock, and the rate on the copier's snapshot and the clock.
/// </summary>
static class MigrationStatusProjection
{
    /// <param name="checkpoints">The rows the store holds.</param>
    /// <param name="hostOpenedAt">When a host first opened on SQL, or null.</param>
    /// <param name="cancelRequestedAt">The cancel marker, or null.</param>
    /// <param name="copier">What the copier in this process is doing.</param>
    /// <param name="copyableCategoryIds">The categories this build has a reader and a writer for.</param>
    /// <param name="retentionFor">How long SQL keeps a category's rows, or null for ever, as <see cref="MigrationCopiesFromRules.RetentionFor" /> gives it.</param>
    /// <param name="now">The current time in UTC.</param>
    /// <param name="includeErrors">Whether the caller may read error text.</param>
    /// <param name="acknowledgedAt">When the operator acknowledged the finished copy, or null.</param>
    public static Contracts.MigrationStatus Build(
        IReadOnlyList<MigrationCheckpoint> checkpoints,
        DateTime? hostOpenedAt,
        DateTime? cancelRequestedAt,
        MigrationCopierSnapshot copier,
        IReadOnlyCollection<string> copyableCategoryIds,
        Func<string, TimeSpan?> retentionFor,
        DateTime now,
        bool includeErrors,
        DateTime? acknowledgedAt = null)
    {
        var phase = MigrationCheckpointRules.Phase(checkpoints, cancelRequestedAt, copyableCategoryIds, acknowledgedAt);
        var copierStopped = copier.RunState == MigrationCopierRunState.Stopped;
        IEnumerable<Entry> notStarted = checkpoints.Count == 0
            ? []
            : MigrationCheckpointRules.NotStartedOptional(checkpoints)
                .Select(category => new Entry(null, category, MigrationCategoryView.NotStarted(category, copyableCategoryIds.Contains(category.Id))));
        var entries = checkpoints
            .Select(checkpoint => Entry.Of(checkpoint, copyableCategoryIds))
            .Concat(notStarted)
            .ToArray();
        var views = entries.Select(entry => entry.View).ToArray();

        return new Contracts.MigrationStatus
        {
            Phase = Phase(phase),
            CancelRequestedAt = cancelRequestedAt,
            HostOpenedAt = hostOpenedAt,
            Copier = Copier(copier, includeErrors),
            Required = RequiredCounts([.. views.Where(view => view.Kind != MigrationCategoryKind.Optional)]),
            Optional = OptionalCounts([.. views.Where(view => view.Kind == MigrationCategoryKind.Optional)], copier),
            AvailableActions = [.. MigrationCheckpointRules.AvailableActions(phase, copierStopped).Select(Action)],
            Categories =
            [
                .. entries
                    .Select(entry => Category(entry, phase, copier, includeErrors, RowsPerSecond(entry.View, copier, now), CopyRange(entry, phase, copierStopped, retentionFor, hostOpenedAt, now)))
                    .InContractOrder()
            ]
        };
    }

    /// <summary>Required by order, then optional by order, then the rows under ids this build does not know, by id.</summary>
    public static IOrderedEnumerable<Contracts.MigrationCategoryStatus> InContractOrder(this IEnumerable<Contracts.MigrationCategoryStatus> categories) =>
        categories
            .OrderBy(category => category.Kind is null)
            .ThenBy(category => category.Kind)
            .ThenBy(category => category.Order)
            .ThenBy(category => category.CategoryId, StringComparer.Ordinal);

    static Contracts.MigrationCategoryCounts RequiredCounts(MigrationCategoryView[] views) => new()
    {
        Total = views.Length,
        Done = Count(views, MigrationOperatorState.Done),
        Abandoned = Count(views, MigrationOperatorState.Abandoned),
        Failed = Count(views, MigrationOperatorState.Failed),
        Copying = Count(views, MigrationOperatorState.Copying)
    };

    static Contracts.MigrationOptionalCategoryCounts OptionalCounts(MigrationCategoryView[] views, MigrationCopierSnapshot copier) => new()
    {
        Total = views.Length,
        NotStarted = Count(views, MigrationOperatorState.NotStarted),
        Done = Count(views, MigrationOperatorState.Done),
        Abandoned = Count(views, MigrationOperatorState.Abandoned),
        Failed = Count(views, MigrationOperatorState.Failed),
        Copying = views.Count(view => Shown(view, copier) == Contracts.MigrationOperatorState.Copying),
        Waiting = views.Count(view => Shown(view, copier) == Contracts.MigrationOperatorState.Waiting),
        Paused = Count(views, MigrationOperatorState.Paused),
        CopiedCount = views.Sum(view => view.CopiedCount),
        SkippedCount = views.Sum(view => view.SkippedCount),
        AlreadyPresentCount = views.Sum(view => view.AlreadyPresentCount),
        SourceTotal = views.Length > 0 && views.All(view => view.SourceTotal is not null) ? views.Sum(view => view.SourceTotal) : null
    };

    static Contracts.MigrationOperatorState Shown(MigrationCategoryView view, MigrationCopierSnapshot copier) =>
        view is { OperatorState: MigrationOperatorState.Copying, Kind: MigrationCategoryKind.Optional }
        && !(copier.RunState == MigrationCopierRunState.Running && copier.CurrentCategoryId == view.CategoryId)
            ? Contracts.MigrationOperatorState.Waiting
            : OperatorState(view.OperatorState);

    static int Count(MigrationCategoryView[] views, MigrationOperatorState state) => views.Count(view => view.OperatorState == state);

    static Contracts.MigrationCopierStatus Copier(MigrationCopierSnapshot snapshot, bool includeErrors) => new()
    {
        RunState = RunState(snapshot.RunState),
        CurrentCategoryId = snapshot.CurrentCategoryId,
        StartedAt = snapshot.StartedAt,
        StoppedAt = snapshot.StoppedAt,
        HasError = snapshot.LastError is not null,
        LastError = includeErrors ? snapshot.LastError : null
    };

    static Contracts.MigrationCategoryStatus Category(Entry entry, MigrationCopyPhase phase, MigrationCopierSnapshot copier, bool includeErrors, double? rowsPerSecond, Contracts.MigrationCopyRange? copyRange)
    {
        var view = entry.View;
        var copierStopped = copier.RunState == MigrationCopierRunState.Stopped;

        return new()
        {
            CategoryId = view.CategoryId,
            Kind = Kind(view.Kind),
            Order = view.Order,
            MustFollow = view.MustFollow,
            OperatorState = Shown(view, copier),
            StoredState = view.StoredState is { } stored ? StoredState(stored) : null,
            Copyable = view.Copyable,
            CopiedCount = view.CopiedCount,
            SkippedCount = view.SkippedCount,
            AlreadyPresentCount = view.AlreadyPresentCount,
            SourceTotal = view.SourceTotal,
            RowsPerSecond = rowsPerSecond,
            SkipReasons = [.. view.SkipReasons.Select(SkipReason)],
            StartedAt = view.StartedAt,
            LastProgressAt = view.LastProgressAt,
            SettledAt = view.SettledAt,
            HasError = view.LastError is not null,
            LastError = includeErrors ? view.LastError : null,
            CopyRange = copyRange,
            AvailableActions = entry.Category is { } category
                ? [.. MigrationCheckpointRules.CategoryActions(category, entry.Checkpoint, phase, view.Copyable, copierStopped).Select(Action)]
                : [],
            Version = view.Version
        };
    }

    static double? RowsPerSecond(MigrationCategoryView view, MigrationCopierSnapshot copier, DateTime now)
    {
        if (copier.RunState != MigrationCopierRunState.Running || copier.CurrentCategoryId != view.CategoryId || copier.CategoryStartedAt is not { } categoryStartedAt)
        {
            return null;
        }

        var processed = view.CopiedCount + view.SkippedCount + view.AlreadyPresentCount - copier.ProcessedAtCategoryStart;
        var seconds = (now - categoryStartedAt).TotalSeconds;

        return processed > 0 && seconds > 0 ? Math.Round(processed / seconds, 1, MidpointRounding.AwayFromZero) : null;
    }

    static Contracts.MigrationCopyRange? CopyRange(Entry entry, MigrationCopyPhase phase, bool copierStopped, Func<string, TimeSpan?> retentionFor, DateTime? hostOpenedAt, DateTime now)
    {
        if (entry.Category is not { HasWindow: true } category)
        {
            return null;
        }

        var retention = retentionFor(category.Id);
        var lockReason = MigrationCopiesFromRules.Lock(phase, entry.Checkpoint);
        var takesDate = lockReason is null
            || MigrationCheckpointRules.CategoryActions(category, entry.Checkpoint, phase, entry.View.Copyable, copierStopped).Contains(MigrationCopyAction.Start);
        var latest = MigrationCopiesFromRules.Latest(hostOpenedAt);
        var lowerBound = entry.Checkpoint is { } checkpoint ? MigrationCopiesFromRules.LowerBound(checkpoint) : (MigrationLowerBound?)null;

        return new Contracts.MigrationCopyRange
        {
            LowerBound = lowerBound is { } bound ? LowerBound(bound) : null,
            CopiesFrom = lowerBound == MigrationLowerBound.Date ? entry.View.CopiesFrom : null,
            CopiedBackTo = entry.View.CopiedBackTo,
            Changeable = lockReason is null,
            LockReason = lockReason is { } reason ? Lock(reason) : null,
            Earliest = takesDate ? MigrationCopiesFromRules.Earliest(retention, now, latest) : null,
            Latest = takesDate ? latest : null,
            AcceptsNoLowerBound = retention is null
        };
    }

    static Contracts.MigrationSkipReasonCount SkipReason(MigrationCategoryView.SkipReasonCount reason) => new()
    {
        Reason = JsonNamingPolicy.CamelCase.ConvertName(reason.Reason.ToString()),
        Count = reason.Count,
        Benign = reason.Benign,
        Permanent = reason.Permanent
    };

    static Contracts.MigrationPhase Phase(MigrationCopyPhase phase) => phase switch
    {
        MigrationCopyPhase.None => Contracts.MigrationPhase.None,
        MigrationCopyPhase.NotStarted => Contracts.MigrationPhase.NotStarted,
        MigrationCopyPhase.Waiting => Contracts.MigrationPhase.Waiting,
        MigrationCopyPhase.Copying => Contracts.MigrationPhase.Copying,
        MigrationCopyPhase.Paused => Contracts.MigrationPhase.Paused,
        MigrationCopyPhase.Cancelling => Contracts.MigrationPhase.Cancelling,
        MigrationCopyPhase.Failed => Contracts.MigrationPhase.Failed,
        MigrationCopyPhase.Finished => Contracts.MigrationPhase.Finished,
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, "The contract has no value for that phase.")
    };

    public static Contracts.MigrationAction Action(MigrationCopyAction action) => action switch
    {
        MigrationCopyAction.Start => Contracts.MigrationAction.Start,
        MigrationCopyAction.Pause => Contracts.MigrationAction.Pause,
        MigrationCopyAction.Resume => Contracts.MigrationAction.Resume,
        MigrationCopyAction.Retry => Contracts.MigrationAction.Retry,
        MigrationCopyAction.Abandon => Contracts.MigrationAction.Abandon,
        MigrationCopyAction.Cancel => Contracts.MigrationAction.Cancel,
        MigrationCopyAction.Acknowledge => Contracts.MigrationAction.Acknowledge,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "The contract has no value for that action.")
    };

    static Contracts.MigrationCopierRunState RunState(MigrationCopierRunState state) => state switch
    {
        MigrationCopierRunState.Idle => Contracts.MigrationCopierRunState.Idle,
        MigrationCopierRunState.Running => Contracts.MigrationCopierRunState.Running,
        MigrationCopierRunState.Stopping => Contracts.MigrationCopierRunState.Stopping,
        MigrationCopierRunState.Stopped => Contracts.MigrationCopierRunState.Stopped,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The contract has no value for that run state.")
    };

    static Contracts.MigrationCategoryKind? Kind(MigrationCategoryKind? kind) => kind switch
    {
        null => null,
        MigrationCategoryKind.Required => Contracts.MigrationCategoryKind.Required,
        MigrationCategoryKind.Optional => Contracts.MigrationCategoryKind.Optional,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The contract has no value for that kind.")
    };

    static Contracts.MigrationOperatorState OperatorState(MigrationOperatorState state) => state switch
    {
        MigrationOperatorState.NotStarted => Contracts.MigrationOperatorState.NotStarted,
        MigrationOperatorState.Copying => Contracts.MigrationOperatorState.Copying,
        MigrationOperatorState.Paused => Contracts.MigrationOperatorState.Paused,
        MigrationOperatorState.Done => Contracts.MigrationOperatorState.Done,
        MigrationOperatorState.Failed => Contracts.MigrationOperatorState.Failed,
        MigrationOperatorState.Abandoned => Contracts.MigrationOperatorState.Abandoned,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The contract has no value for that operator state.")
    };

    static Contracts.MigrationLowerBound LowerBound(MigrationLowerBound lowerBound) => lowerBound switch
    {
        MigrationLowerBound.Date => Contracts.MigrationLowerBound.Date,
        MigrationLowerBound.None => Contracts.MigrationLowerBound.None,
        _ => throw new ArgumentOutOfRangeException(nameof(lowerBound), lowerBound, "The contract has no value for that lower bound.")
    };

    static Contracts.MigrationCopiesFromLock Lock(MigrationCopiesFromLock lockReason) => lockReason switch
    {
        MigrationCopiesFromLock.CopyFinished => Contracts.MigrationCopiesFromLock.CopyFinished,
        MigrationCopiesFromLock.CopyCancelling => Contracts.MigrationCopiesFromLock.CopyCancelling,
        MigrationCopiesFromLock.CategoryNotStarted => Contracts.MigrationCopiesFromLock.CategoryNotStarted,
        MigrationCopiesFromLock.CategoryAbandoned => Contracts.MigrationCopiesFromLock.CategoryAbandoned,
        MigrationCopiesFromLock.CategoryFailed => Contracts.MigrationCopiesFromLock.CategoryFailed,
        _ => throw new ArgumentOutOfRangeException(nameof(lockReason), lockReason, "The contract has no value for that lock.")
    };

    static Contracts.MigrationStoredState StoredState(MigrationCategoryState state) => state switch
    {
        MigrationCategoryState.NotStarted => Contracts.MigrationStoredState.NotStarted,
        MigrationCategoryState.InProgress => Contracts.MigrationStoredState.InProgress,
        MigrationCategoryState.Complete => Contracts.MigrationStoredState.Complete,
        MigrationCategoryState.CompleteWithErrors => Contracts.MigrationStoredState.CompleteWithErrors,
        MigrationCategoryState.Halted => Contracts.MigrationStoredState.Halted,
        MigrationCategoryState.Abandoned => Contracts.MigrationStoredState.Abandoned,
        MigrationCategoryState.Blocked => Contracts.MigrationStoredState.Blocked,
        MigrationCategoryState.Paused => Contracts.MigrationStoredState.Paused,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The contract has no value for that stored state.")
    };

    /// <param name="Checkpoint">The row, or null for an optional category with no row.</param>
    /// <param name="Category">The registry's category, or null for a row under an id this build does not know.</param>
    sealed record Entry(MigrationCheckpoint? Checkpoint, MigrationCategory? Category, MigrationCategoryView View)
    {
        public static Entry Of(MigrationCheckpoint checkpoint, IReadOnlyCollection<string> copyableCategoryIds)
        {
            var category = MigrationCategoryRegistry.Find(checkpoint.CategoryId);
            return new Entry(checkpoint, category, MigrationCategoryView.From(checkpoint, category, copyableCategoryIds.Contains(checkpoint.CategoryId)));
        }
    }
}
