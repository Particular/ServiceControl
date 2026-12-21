namespace TestingTool.Contracts;

/// <summary>Live status of the direct timeout-queue writer, returned by <c>GET /api/timeout-bypass/status</c>.</summary>
public sealed class TimeoutBypassStatus
{
    /// <summary>Whether the writer is currently emitting timeout events.</summary>
    public bool Running { get; init; }

    /// <summary>Target rate in timeout lifecycles/second (0 if idle).</summary>
    public double Rate { get; init; }

    /// <summary>Timeout lifecycles actually written per second during the current run (0 if idle).</summary>
    public double AchievedRate { get; init; }

    /// <summary>Total timeout protocol events written to the timeout ingestion queue since process start.</summary>
    public long EventsWritten { get; init; }

    /// <summary>Total timeout protocol events that failed to send since process start.</summary>
    public long EventsFailed { get; init; }

    /// <summary>When the current run started (UTC ISO 8601, null if idle).</summary>
    public string? StartedAt { get; init; }
}
