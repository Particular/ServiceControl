namespace ServiceControl.Api.Contracts;

using System;

/// <summary>
/// Response body for <c>POST /api/maintenance/retention/purge</c>. The <c>Status</c> field signals the
/// outcome: <c>started</c> (202), <c>alreadyRunning</c> (409),
/// <c>error</c> (400, with a <c>Reason</c>), or <c>notSupported</c> (501).
/// </summary>
public class RetentionPurgeResponse
{
    public RetentionPurgeStatus Status { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? ErrorCutoff { get; set; }

    public DateTime? EventsCutoff { get; set; }

    /// <summary>A human-readable reason included when the operation is not supported or cannot start.</summary>
    public string Reason { get; set; }
}