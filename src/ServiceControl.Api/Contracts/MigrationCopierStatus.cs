#nullable enable
namespace ServiceControl.Api.Contracts;

using System;

/// <summary>What the background copier is doing in this process right now.</summary>
public class MigrationCopierStatus
{
    public MigrationCopierRunState RunState { get; set; }

    /// <summary>The category the running copy is on. Absent when no run is active.</summary>
    public string? CurrentCategoryId { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? StoppedAt { get; set; }

    /// <summary>Whether the last run stopped on an error. Present for every caller.</summary>
    public bool HasError { get; set; }

    /// <summary>Why the last run stopped. Present only for a caller who holds <c>error:migration:manage</c>.</summary>
    public string? LastError { get; set; }
}
