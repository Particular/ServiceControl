namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Diagnostics.CodeAnalysis;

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
}
