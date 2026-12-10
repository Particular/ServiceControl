namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// One category as the status API shows it: the row's facts plus what the rules derive from them. An optional category
/// that has no row is shown as NotStarted with zero counts.
/// </summary>
/// <param name="Kind">The category's kind, or null when the registry does not know the id, which a row from a newer build can carry.</param>
/// <param name="Copyable">Whether this build has a reader and a writer for the category.</param>
/// <param name="SkipReasons">How many rows each reason skipped, the biggest count first, then by reason name.</param>
/// <param name="CopiesFrom">The oldest walk date a windowed category copies, as its row holds it. Null for no lower bound, for a category with no row, and for a category without a window.</param>
/// <param name="CopiedBackTo">The walk date of the last row a windowed category's walk passed, copied or not, read from its date cursor. Null until a committed batch leaves a date cursor, and for a category without a window.</param>
/// <param name="StoredState">The state the row stores, or null for a category with no row.</param>
public sealed record MigrationCategoryView(
    string CategoryId,
    MigrationCategoryKind? Kind,
    int? Order,
    string? MustFollow,
    bool HasWindow,
    MigrationOperatorState OperatorState,
    MigrationCategoryState? StoredState,
    bool Copyable,
    long CopiedCount,
    long SkippedCount,
    long AlreadyPresentCount,
    long? SourceTotal,
    IReadOnlyList<MigrationCategoryView.SkipReasonCount> SkipReasons,
    DateTime? StartedAt,
    DateTime? LastProgressAt,
    DateTime? SettledAt,
    string? LastError,
    DateTime? CopiesFrom,
    DateTime? CopiedBackTo,
    long Version)
{
    public static MigrationCategoryView From(MigrationCheckpoint checkpoint, MigrationCategory? category, bool copyable) =>
        new(
            checkpoint.CategoryId,
            category?.Kind,
            category?.Order,
            category?.MustFollow,
            category?.HasWindow ?? false,
            MigrationCheckpointRules.OperatorState(checkpoint.State),
            checkpoint.State,
            copyable,
            checkpoint.CopiedCount,
            checkpoint.SkippedCount,
            checkpoint.AlreadyPresentCount,
            checkpoint.SourceTotal,
            SkipReasonsOf(checkpoint),
            checkpoint.StartedAt,
            checkpoint.LastProgressAt,
            checkpoint.SettledAt,
            checkpoint.LastError,
            category?.HasWindow == true ? MigrationCheckpointRules.CopiesFromOf(checkpoint) : null,
            CopiedBackToOf(checkpoint, category),
            checkpoint.Version);

    public static MigrationCategoryView NotStarted(MigrationCategory category, bool copyable) =>
        new(category.Id, category.Kind, category.Order, category.MustFollow, category.HasWindow, MigrationOperatorState.NotStarted, null, copyable,
            0, 0, 0, null, [], null, null, null, null, null, null, 0);

    static DateTime? CopiedBackToOf(MigrationCheckpoint checkpoint, MigrationCategory? category) =>
        category?.HasWindow == true && MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) ? cursor.At : null;

    static IReadOnlyList<SkipReasonCount> SkipReasonsOf(MigrationCheckpoint checkpoint) =>
        checkpoint.SkipReasons is not { Count: > 0 } counts
            ? []
            : [.. counts
                .OrderByDescending(entry => entry.Value)
                .ThenBy(entry => entry.Key.ToString(), StringComparer.Ordinal)
                .Select(entry => new SkipReasonCount(entry.Key, entry.Value, entry.Key.IsBenign(), entry.Key.IsPermanent()))];

    /// <summary>How many rows one reason skipped, whether the loss matters, and whether a retry can fix it.</summary>
    public sealed record SkipReasonCount(MigrationSkipReason Reason, long Count, bool Benign, bool Permanent);
}
