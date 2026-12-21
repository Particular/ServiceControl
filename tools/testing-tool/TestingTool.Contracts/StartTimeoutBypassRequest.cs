namespace TestingTool.Contracts;

/// <summary>
/// Request body for <c>POST /api/timeout-bypass/start</c>. Starts the direct timeout-queue writer,
/// which writes saga timeout protocol events straight to the timeout ingestion queue of ServiceControl.
/// </summary>
public sealed class StartTimeoutBypassRequest
{
    /// <summary>Target rate in timeout lifecycles/second. Defaults to 10. A lifecycle is three wire events.</summary>
    public double? Rate { get; init; }

    /// <summary>Optional auto-stop duration in seconds. Null/0 = run until explicitly stopped.</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>Parallel worker tasks drawing from the run's shared send budget. Defaults to the processor count.</summary>
    public int? Parallelism { get; init; }
}
