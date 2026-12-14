#nullable enable
namespace ServiceControl.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// What the operator's actions do to one category's checkpoint: retry and abandon, which the guided run takes for a
/// required category with ServiceControl stopped and ServicePulse takes for an optional one, and the start, pause, resume
/// and copies-from date change that only ServicePulse takes.
/// </summary>
static class MigrationOperatorCommands
{
    /// <summary>
    /// The row a start writes for an optional category that has no row: NotStarted, with StartedAt at
    /// <paramref name="utcNow" /> and, for a windowed category, the window that copies from <paramref name="copiesFrom" />.
    /// </summary>
    public static MigrationCheckpoint StartRow(string categoryId, DateTime utcNow, DateTime? copiesFrom)
    {
        var (startedAt, windowSeconds) = MigrationCopiesFromRules.WindowFor(utcNow, copiesFrom);
        return new MigrationCheckpoint(categoryId, MigrationCategoryState.NotStarted, null, 0, 0, null, null, startedAt, null, null, null) { StartedWindowSeconds = windowSeconds };
    }

    /// <summary>
    /// The row a pause saves: Paused, with everything else kept, so a resume carries on from the cursor.
    /// </summary>
    public static MigrationCheckpoint PauseRow(MigrationCheckpoint row) =>
        row with { State = MigrationCategoryState.Paused };

    /// <summary>
    /// The row a resume saves: InProgress from a Paused row, and a copying row unchanged.
    /// </summary>
    public static MigrationCheckpoint ResumeRow(MigrationCheckpoint row) =>
        row.State == MigrationCategoryState.Paused ? row with { State = MigrationCategoryState.InProgress } : row;

    /// <summary>
    /// The row a copies-from date change saves. Every state keeps its cursor, counts, skip reasons and LastProgressAt, so
    /// nothing is read again; the date is stored as the window back from StartedAt, which a row no run has stamped takes
    /// from <paramref name="utcNow" />. A Complete row moved to an earlier date, or to no lower bound, is reopened as
    /// InProgress with SettledAt and LastError cleared, unless its cursor is already older than the new date. A Failed row
    /// keeps its state and takes the date after a retry. The source total is cleared only when the row will read again,
    /// because a row that stays settled is never estimated again; the caller estimates it again for the new date.
    /// </summary>
    /// <param name="row">The stored row. Never an Abandoned row, or a Failed row whose category cannot be retried.</param>
    /// <param name="copiesFrom">The new date, in UTC at whole seconds, or null for no lower bound.</param>
    /// <exception cref="ArgumentException"><paramref name="row" /> is Abandoned, or Failed in a category that cannot be retried, so no date can take effect.</exception>
    public static MigrationCheckpoint MoveCopiesFromRow(MigrationCheckpoint row, DateTime? copiesFrom, DateTime utcNow)
    {
        if (row.State == MigrationCategoryState.Abandoned || (row.State.IsFailed() && !MigrationCheckpointRules.CanBeRetriedOnceOpen(row.CategoryId)))
        {
            throw new ArgumentException($"{row.CategoryId} is {row.State}, so a new copies-from date would never take effect.", nameof(row));
        }

        var (startedAt, windowSeconds) = MigrationCopiesFromRules.WindowFor(row.StartedAt ?? utcNow, copiesFrom);
        var moved = row with { StartedAt = startedAt, StartedWindowSeconds = windowSeconds };

        if (row.State == MigrationCategoryState.Complete && IsEarlier(copiesFrom, MigrationCheckpointRules.CopiesFromOf(row)) && !CursorIsOlderThan(row, copiesFrom))
        {
            moved = moved with { State = MigrationCategoryState.InProgress, SettledAt = null, LastError = null };
        }

        return ReadsAgain(moved) ? moved with { SourceTotal = null } : moved;
    }

    /// <summary>
    /// Whether the copier will read the row again, so a total saved for its date has to be estimated again. A row that stays
    /// settled, and one whose cursor is already older than its date, is never estimated again.
    /// </summary>
    public static bool ReadsAgain(MigrationCheckpoint row) =>
        row.State is MigrationCategoryState.NotStarted or MigrationCategoryState.InProgress or MigrationCategoryState.Paused
        && !MigrationCheckpointRules.RangeIsExhausted(row with { State = MigrationCategoryState.InProgress });

    static bool IsEarlier(DateTime? requested, DateTime? stored) =>
        stored is { } current && (requested is not { } date || date < current);

    static bool CursorIsOlderThan(MigrationCheckpoint row, DateTime? copiesFrom) =>
        copiesFrom is { } date && MigrationDateCursor.TryParse(row.Cursor, out var cursor) && cursor.At < date;

    /// <summary>
    /// The reset a retry saves: back to NotStarted with the cursor, counts, skip reasons, settle time and error
    /// cleared, so the next copy reads the whole category again. It keeps StartedAt and LastProgressAt, and throws InvalidOperationException for a category that cannot be retried.
    /// </summary>
    public static MigrationCheckpoint Retry(MigrationCheckpoint checkpoint)
    {
        if (!checkpoint.CanBeRetried())
        {
            throw new InvalidOperationException($"{checkpoint.CategoryId} is {checkpoint.State.CustomerState()}, and only a Failed category can be retried.");
        }

        return checkpoint with
        {
            State = MigrationCategoryState.NotStarted,
            Cursor = null,
            CopiedCount = 0,
            SkippedCount = 0,
            AlreadyPresentCount = 0,
            SkipReasons = null,
            SettledAt = null,
            LastError = null
        };
    }

    /// <summary>
    /// Reads the category's checkpoint and hands its retry reset to the target, against the version that read
    /// returned. A copy that saved the row in between makes it throw MigrationCheckpointConflictException.
    /// </summary>
    public static async Task<MigrationCheckpoint> ApplyRetry(IMigrationCheckpointStore checkpointStore, IMigrationTarget target, string categoryId, CancellationToken cancellationToken = default)
    {
        var checkpoint = await checkpointStore.Read(categoryId, cancellationToken)
            ?? throw new InvalidOperationException($"No migration has started {categoryId}, so there is nothing to retry.");

        return await target.ResetForRetry(Retry(checkpoint), cancellationToken);
    }

    /// <summary>
    /// The row an abandon saves: Abandoned, settled at <paramref name="utcNow" />, with the cursor, counts, skip reasons and
    /// error kept as the size of the loss and its cause.
    /// </summary>
    public static MigrationCheckpoint Abandon(MigrationCheckpoint checkpoint, DateTime utcNow) =>
        checkpoint with { State = MigrationCategoryState.Abandoned, SettledAt = utcNow };

    /// <summary>
    /// The categories whose rows depend on this one's rows, through data links only and at any depth, deepest first.
    /// </summary>
    public static IReadOnlyList<string> CategoriesThatNeedItsData(string categoryId, IReadOnlyList<MigrationCategory> categories)
    {
        var dependants = new List<string>();

        foreach (var dependant in categories.Where(category => category.MustFollow == categoryId && category.MustFollowIsDataLink))
        {
            dependants.AddRange(CategoriesThatNeedItsData(dependant.Id, categories));
            dependants.Add(dependant.Id);
        }

        return dependants;
    }

    /// <summary>
    /// Abandons the category and every unfinished category that needs its data, saving the named one last so a stopped
    /// command can be run again. Returns the rows it saved, dependants first, and logs each one. A copy still writing to the
    /// named row makes it throw MigrationCheckpointConflictException before any dependant is abandoned.
    /// </summary>
    public static async Task<IReadOnlyList<MigrationCheckpoint>> ApplyAbandon(IMigrationCheckpointStore checkpointStore, string categoryId, DateTime utcNow, ILogger logger, CancellationToken cancellationToken = default)
    {
        var named = await checkpointStore.Read(categoryId, cancellationToken);

        if (!named.CanBeAbandoned())
        {
            throw new InvalidOperationException($"{named.CategoryId} is {named.State.CustomerState()} and cannot be abandoned.");
        }

        // Saved unchanged to move its version. A copy still running on it then fails on its next batch.
        if (named is not null)
        {
            named = await checkpointStore.Upsert(named, cancellationToken);
        }

        var abandoned = new List<MigrationCheckpoint>();

        foreach (var dependantId in CategoriesThatNeedItsData(categoryId, MigrationCategoryRegistry.All))
        {
            var dependant = await checkpointStore.Read(dependantId, cancellationToken);

            if (dependant?.State.IsFinished() == true)
            {
                continue;
            }

            abandoned.Add(await checkpointStore.Upsert(
                dependant is null ? AbandonedRow(dependantId, utcNow) : dependant with { State = MigrationCategoryState.Abandoned, SettledAt = utcNow },
                cancellationToken));
            logger.LogInformation("Abandoned category {CategoryId}, which was {PreviousState}, because it needs the data of {AbandonedCategoryId}", dependantId, StateBefore(dependant), categoryId);
        }

        abandoned.Add(await checkpointStore.Upsert(named is null ? AbandonedRow(categoryId, utcNow) : Abandon(named, utcNow), cancellationToken));
        logger.LogInformation("Abandoned category {CategoryId}, which was {PreviousState}", categoryId, StateBefore(named));
        return abandoned;
    }

    static string StateBefore(MigrationCheckpoint? checkpoint) => checkpoint?.State.ToString() ?? "never started";

    // A category with no row gets an Abandoned one of its own, so no later copy seeds and copies it.
    public static MigrationCheckpoint AbandonedRow(string categoryId, DateTime utcNow) =>
        new(categoryId, MigrationCategoryState.Abandoned, null, 0, 0, null, null, null, null, utcNow, null);
}
