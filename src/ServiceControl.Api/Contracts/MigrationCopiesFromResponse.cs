#nullable enable
namespace ServiceControl.Api.Contracts;

/// <summary>Response body for <c>PUT /api/migration/categories/{categoryId}/copies-from</c>.</summary>
public class MigrationCopiesFromResponse
{
    public MigrationCopiesFromOutcome Outcome { get; set; }

    /// <summary>One sentence saying why the request was refused. Absent when the date changed or was already set.</summary>
    public string? Reason { get; set; }

    /// <summary>The status after the request. Absent when the storage has no migration to control.</summary>
    public MigrationStatus? Status { get; set; }
}
