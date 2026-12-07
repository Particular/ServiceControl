#nullable enable
namespace ServiceControl.Api.Contracts;

/// <summary>Response body for the <c>POST</c> routes under <c>/api/migration</c>.</summary>
public class MigrationActionResponse
{
    public MigrationActionOutcome Outcome { get; set; }

    /// <summary>One sentence saying why the request was refused. Absent when it was accepted.</summary>
    public string? Reason { get; set; }

    /// <summary>The status after the action. Absent when the storage has no migration to control.</summary>
    public MigrationStatus? Status { get; set; }
}
