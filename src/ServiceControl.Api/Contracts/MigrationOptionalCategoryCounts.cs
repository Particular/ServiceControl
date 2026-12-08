namespace ServiceControl.Api.Contracts;

/// <summary>
/// How many optional categories are in each operator state, plus the rows they have accounted for between them.
/// </summary>
public class MigrationOptionalCategoryCounts
{
    /// <summary>Every optional category this build knows once any row exists, with or without a row of its own.</summary>
    public int Total { get; set; }

    public int NotStarted { get; set; }

    public int Done { get; set; }

    public int Abandoned { get; set; }

    public int Failed { get; set; }

    /// <summary>The optional category the copier is on. At most one.</summary>
    public int Copying { get; set; }

    /// <summary>The optional categories that are outstanding but not the one the copier is on. <see cref="Copying"/> and this count together are the categories the copy has yet to finish.</summary>
    public int Waiting { get; set; }

    public int Paused { get; set; }

    public long CopiedCount { get; set; }

    public long SkippedCount { get; set; }

    public long AlreadyPresentCount { get; set; }

    /// <summary>The sum of the categories' source totals. Present only when every optional category has one.</summary>
    public long? SourceTotal { get; set; }
}
