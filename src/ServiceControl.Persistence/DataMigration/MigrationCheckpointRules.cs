namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

/// <summary>
/// The rules the guided run, the status API, the background copier and the operator commands share for reading the
/// checkpoint rows. Pure functions over the rows, the cancel marker and whether the copier stopped, with no I/O.
/// </summary>
public static class MigrationCheckpointRules
{
    /// <summary>
    /// Whether the category is still work left before the migration is finished: it is not Complete or Abandoned,
    /// unless it is an optional category that never started and is not selected. <paramref name="selected" /> is
    /// true when ServicePulse has written the category's row, and is ignored for a required category.
    /// </summary>
    public static bool IsOutstanding(this MigrationCheckpoint checkpoint, MigrationCategoryKind kind, bool selected) =>
        !checkpoint.State.IsFinished()
        && !(kind == MigrationCategoryKind.Optional
            && checkpoint.State == MigrationCategoryState.NotStarted
            && checkpoint.StartedAt is null
            && !selected);

    /// <summary>
    /// Whether a retry takes the category: a Failed row. Never a missing row.
    /// </summary>
    public static bool CanBeRetried(this MigrationCheckpoint? checkpoint) =>
        checkpoint is not null && checkpoint.State.IsFailed();

    /// <summary>
    /// Whether an abandon takes the category: any state but Complete or Abandoned, even with no row.
    /// A null checkpoint means the category has no row.
    /// </summary>
    public static bool CanBeAbandoned([NotNullWhen(false)] this MigrationCheckpoint? checkpoint) =>
        checkpoint is null || !checkpoint.State.IsFinished();

    /// <summary>
    /// Whether an optional category can be retried once a host has opened on the target. The event log cannot: SQL
    /// renumbers its items and copied rows cannot be told from live ones, so a retry could neither delete what the first
    /// copy wrote nor read it again without duplicating it. The target refuses that retry too.
    /// </summary>
    public static bool CanBeRetriedOnceOpen(string categoryId) => categoryId != MigrationCategoryIds.EventLog;

    /// <summary>
    /// The state an operator is shown for a category: NotStarted for an optional category with no row, otherwise folded
    /// from the stored state.
    /// </summary>
    public static MigrationOperatorState OperatorState(MigrationCheckpoint? checkpoint) =>
        checkpoint is null ? MigrationOperatorState.NotStarted : OperatorState(checkpoint.State);

    public static MigrationOperatorState OperatorState(MigrationCategoryState state) => state switch
    {
        MigrationCategoryState.NotStarted or MigrationCategoryState.InProgress or MigrationCategoryState.Blocked => MigrationOperatorState.Copying,
        MigrationCategoryState.Paused => MigrationOperatorState.Paused,
        MigrationCategoryState.Complete => MigrationOperatorState.Done,
        MigrationCategoryState.Halted or MigrationCategoryState.CompleteWithErrors => MigrationOperatorState.Failed,
        MigrationCategoryState.Abandoned => MigrationOperatorState.Abandoned,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "This build has no operator state for that stored state.")
    };

    /// <summary>
    /// The rows of the optional categories that are not Done or Abandoned, Paused and Failed ones included, in registry
    /// order. A row under an id the registry does not know is left out, because it counts as required, as the startup
    /// gates treat it.
    /// </summary>
    public static IReadOnlyList<MigrationCheckpoint> OutstandingOptional(IReadOnlyList<MigrationCheckpoint> checkpoints) =>
    [.. checkpoints
        .Select(checkpoint => (Checkpoint: checkpoint, Category: MigrationCategoryRegistry.Find(checkpoint.CategoryId)))
        .Where(row => row.Category?.Kind == MigrationCategoryKind.Optional && !row.Checkpoint.State.IsFinished())
        .OrderBy(row => row.Category!.Order)
        .Select(row => row.Checkpoint)];

    /// <summary>
    /// The optional categories that have no row, because ServicePulse has neither started nor abandoned them, in registry order.
    /// </summary>
    public static IReadOnlyList<MigrationCategory> NotStartedOptional(IReadOnlyList<MigrationCheckpoint> checkpoints)
    {
        var withRow = checkpoints.Select(checkpoint => checkpoint.CategoryId).ToHashSet(StringComparer.Ordinal);

        return [.. MigrationCategoryRegistry.All
            .Where(category => category.Kind == MigrationCategoryKind.Optional && !withRow.Contains(category.Id))
            .OrderBy(category => category.Order)];
    }

    /// <summary>
    /// The oldest date a windowed category copies, or null for no lower bound. Null too for a row that holds a window but no
    /// StartedAt, which only a row written outside the start route can, because the window counts back from StartedAt.
    /// </summary>
    public static DateTime? CopiesFromOf(MigrationCheckpoint checkpoint) =>
        checkpoint.StartedAt is null ? null : checkpoint.CopiesFrom;

    /// <summary>
    /// Whether a row still copying has nothing left in range: its date cursor is older than its copies-from date, so every
    /// row at or after that date is newer than the cursor and the walk has passed it. A cursor on the date itself is not
    /// exhausted, because rows on that instant with a lower id are still in range. False for a row with no copies-from
    /// date, with a cursor that is not a date cursor, or in any state but InProgress.
    /// </summary>
    public static bool RangeIsExhausted(MigrationCheckpoint checkpoint) =>
        checkpoint.State == MigrationCategoryState.InProgress
        && CopiesFromOf(checkpoint) is { } copiesFrom
        && MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor)
        && cursor.At < copiesFrom;

    /// <summary>
    /// The phase of the background copy, judged from the rows and the cancel marker alone and never from what is running
    /// in this process. <paramref name="copyableCategoryIds" /> are the categories this build has a reader and a writer for.
    /// A phase that needs the operator wins over one that does not: Copying, then Failed, then Paused, then Waiting, then NotStarted.
    /// A Blocked row is not Copying here, because it copies nothing until the category it must follow finishes.
    /// A finished copy that the operator acknowledged is None, as if no migration had touched the database.
    /// </summary>
    public static MigrationCopyPhase Phase(IReadOnlyList<MigrationCheckpoint> checkpoints, DateTime? cancelRequestedAt, IReadOnlyCollection<string> copyableCategoryIds, DateTime? acknowledgedAt = null)
    {
        if (checkpoints.Count == 0)
        {
            return MigrationCopyPhase.None;
        }

        var outstanding = OutstandingOptional(checkpoints);

        if (outstanding.Count == 0 && NotStartedOptional(checkpoints).Count == 0)
        {
            return acknowledgedAt is null ? MigrationCopyPhase.Finished : MigrationCopyPhase.None;
        }

        if (cancelRequestedAt is not null)
        {
            return MigrationCopyPhase.Cancelling;
        }

        if (outstanding.Any(checkpoint => checkpoint.State != MigrationCategoryState.Blocked && OperatorState(checkpoint.State) == MigrationOperatorState.Copying && copyableCategoryIds.Contains(checkpoint.CategoryId)))
        {
            return MigrationCopyPhase.Copying;
        }

        if (outstanding.Any(checkpoint => checkpoint.State.IsFailed()))
        {
            return MigrationCopyPhase.Failed;
        }

        if (outstanding.Any(checkpoint => checkpoint.State == MigrationCategoryState.Paused))
        {
            return MigrationCopyPhase.Paused;
        }

        return outstanding.Count > 0 ? MigrationCopyPhase.Waiting : MigrationCopyPhase.NotStarted;
    }

    /// <summary>
    /// The actions on the whole background copy: cancel while anything is left to copy or start, and again while a cancel
    /// is pending and the copier stopped, because only a cancel or a restart retries an abandon that stopped. A finished copy
    /// offers acknowledge, which <see cref="Phase" /> no longer reports as finished once it is taken.
    /// </summary>
    /// <param name="phase">The phase from <see cref="Phase" />.</param>
    /// <param name="copierStopped">Whether the copier in this process stopped on an error and waits to be woken.</param>
    public static IReadOnlyList<MigrationCopyAction> AvailableActions(MigrationCopyPhase phase, bool copierStopped) => phase switch
    {
        MigrationCopyPhase.NotStarted or MigrationCopyPhase.Copying or MigrationCopyPhase.Paused or MigrationCopyPhase.Failed or MigrationCopyPhase.Waiting => [MigrationCopyAction.Cancel],
        MigrationCopyPhase.Cancelling when copierStopped => [MigrationCopyAction.Cancel],
        MigrationCopyPhase.Finished => [MigrationCopyAction.Acknowledge],
        MigrationCopyPhase.None or MigrationCopyPhase.Cancelling => [],
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, "This build has no actions for that phase.")
    };

    /// <summary>
    /// The actions on one optional category. Nothing while a cancel is pending. A category with no row can be started when
    /// this build can copy it, and abandoned. A copying row can be paused and abandoned, and resumed too when the copier
    /// stopped on an error, so the operator can try again without a restart. A Paused row can be resumed and abandoned. A
    /// Failed row can be retried where <see cref="CanBeRetriedOnceOpen" /> allows, and abandoned. A finished row takes nothing.
    /// </summary>
    /// <param name="category">The category. A required one takes nothing, because the host opens only once every required category is finished.</param>
    /// <param name="checkpoint">The category's row, or null when it has none.</param>
    /// <param name="phase">The phase from <see cref="Phase" />.</param>
    /// <param name="copyable">Whether this build has a reader and a writer for the category.</param>
    /// <param name="copierStopped">Whether the copier in this process stopped on an error and waits to be woken.</param>
    public static IReadOnlyList<MigrationCopyAction> CategoryActions(MigrationCategory category, MigrationCheckpoint? checkpoint, MigrationCopyPhase phase, bool copyable, bool copierStopped)
    {
        if (category.Kind != MigrationCategoryKind.Optional || phase is MigrationCopyPhase.Cancelling or MigrationCopyPhase.None)
        {
            return [];
        }

        return OperatorState(checkpoint) switch
        {
            MigrationOperatorState.NotStarted => copyable ? [MigrationCopyAction.Start, MigrationCopyAction.Abandon] : [MigrationCopyAction.Abandon],
            MigrationOperatorState.Copying when copierStopped && checkpoint!.LastError is not null => [MigrationCopyAction.Pause, MigrationCopyAction.Resume, MigrationCopyAction.Abandon],
            MigrationOperatorState.Copying => [MigrationCopyAction.Pause, MigrationCopyAction.Abandon],
            MigrationOperatorState.Paused => [MigrationCopyAction.Resume, MigrationCopyAction.Abandon],
            MigrationOperatorState.Failed => CanBeRetriedOnceOpen(category.Id) ? [MigrationCopyAction.Retry, MigrationCopyAction.Abandon] : [MigrationCopyAction.Abandon],
            MigrationOperatorState.Done or MigrationOperatorState.Abandoned => [],
            var state => throw new ArgumentOutOfRangeException(nameof(checkpoint), state, "This build has no actions for that operator state.")
        };
    }
}
