#nullable enable
namespace ServiceControl.Api.Contracts;

using System;

/// <summary>How far back a background category copies, how far back it has got, and whether the date can change now.</summary>
public class MigrationCopyRange
{
    /// <summary>Absent until the category starts, because its start sets the bound.</summary>
    public MigrationLowerBound? LowerBound { get; set; }

    /// <summary>The oldest instant copied, in UTC at whole seconds. Present only when <see cref="LowerBound"/> is <see cref="MigrationLowerBound.Date"/>.</summary>
    public DateTime? CopiesFrom { get; set; }

    /// <summary>
    /// The walk date of the last row the copy passed, copied or not: every row from there to the newest is accounted
    /// for. Absent until a committed batch leaves a date cursor.
    /// </summary>
    public DateTime? CopiedBackTo { get; set; }

    /// <summary>Whether the state of the copy allows a date change now. The change still needs <c>error:migration:manage</c>.</summary>
    public bool Changeable { get; set; }

    /// <summary>Why the date cannot change. Absent when <see cref="Changeable"/> is true.</summary>
    public MigrationCopiesFromLock? LockReason { get; set; }

    /// <summary>
    /// The earliest date a start or a change accepts: the start of the UTC day one retention period ago, never later than
    /// <see cref="Latest"/>. Absent when the category can neither start nor change its date now, and for a category
    /// without a retention period. A start without a date copies from here.
    /// </summary>
    public DateTime? Earliest { get; set; }

    /// <summary>
    /// The latest date a start or a change accepts: when ServiceControl first opened on SQL, at whole seconds. Absent when
    /// the category can neither start nor change its date now, and before any host opened on SQL.
    /// </summary>
    public DateTime? Latest { get; set; }

    /// <summary>Whether a change accepts no lower bound, which only a category without a retention period does.</summary>
    public bool AcceptsNoLowerBound { get; set; }
}
