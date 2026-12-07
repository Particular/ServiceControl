#nullable enable
namespace ServiceControl.Api.Contracts;

using System;
using System.Collections.Generic;

/// <summary>
/// One category's checkpoint row, with what the shared rules derive from it. An optional category nobody has started or
/// abandoned has no row and is shown as <see cref="MigrationOperatorState.NotStarted"/> with zero counts.
/// </summary>
public class MigrationCategoryStatus
{
    public required string CategoryId { get; set; }

    /// <summary>Absent when this build does not know the id, which a row from a newer build can carry.</summary>
    public MigrationCategoryKind? Kind { get; set; }

    /// <summary>The order within its kind, counting from 1. Absent when the kind is.</summary>
    public int? Order { get; set; }

    /// <summary>The category that has to finish before this one runs. Absent when nothing has to.</summary>
    public string? MustFollow { get; set; }

    public MigrationOperatorState OperatorState { get; set; }

    /// <summary>Absent for a category with no checkpoint row.</summary>
    public MigrationStoredState? StoredState { get; set; }

    /// <summary>Whether this build has a reader and a writer for the category.</summary>
    public bool Copyable { get; set; }

    public long CopiedCount { get; set; }

    public long SkippedCount { get; set; }

    public long AlreadyPresentCount { get; set; }

    /// <summary>
    /// How many rows the category copies. The guided run counts each required category before it copies it. A category with
    /// a <see cref="CopyRange"/> estimates the rows from its copies-from date to the newest from the source's indexes when
    /// it starts, and again on the next run after a date change that makes it read again. Absent until then, and for a
    /// category the source cannot count cheaply.
    /// </summary>
    public long? SourceTotal { get; set; }

    /// <summary>
    /// How many rows a second the current run has accounted for in this category since it started copying it, to one
    /// decimal. Present only on the category the copier is running, once a batch of this run has committed.
    /// </summary>
    public double? RowsPerSecond { get; set; }

    /// <summary>How many rows each reason skipped, the biggest count first, then by reason name.</summary>
    public List<MigrationSkipReasonCount> SkipReasons { get; set; } = [];

    public DateTime? StartedAt { get; set; }

    public DateTime? LastProgressAt { get; set; }

    public DateTime? SettledAt { get; set; }

    /// <summary>Whether the row carries an error. Present for every caller.</summary>
    public bool HasError { get; set; }

    /// <summary>Why the category stopped or did not run. Present only for a caller who holds <c>error:migration:manage</c>.</summary>
    public string? LastError { get; set; }

    /// <summary>
    /// How far back the category copies, and whether that can change now. Present on the categories that copy from a date,
    /// which walk from the newest row back: the event log and the archived and resolved failed messages. Absent on every
    /// other category.
    /// </summary>
    public MigrationCopyRange? CopyRange { get; set; }

    /// <summary>
    /// The actions the category's routes accept now. Empty for a required category, because it is finished before the host
    /// opens, and while a cancel is pending.
    /// </summary>
    public List<MigrationAction> AvailableActions { get; set; } = [];

    /// <summary>The row's concurrency version, which every save increments. Zero for a category with no row.</summary>
    public long Version { get; set; }
}
