namespace TestingTool.Contracts;

/// <summary>
/// Describes a scenario that can generate error load against ServiceControl.
/// Returned by <c>GET /api/scenarios</c> and rendered in the web UI.
/// </summary>
public sealed class ScenarioInfo
{
    /// <summary>The stable, url-safe scenario name used in API paths.</summary>
    public required string Name { get; init; }

    /// <summary>A short human-readable description of the failure shape this scenario produces.</summary>
    public required string Description { get; init; }

    /// <summary>Human-readable category for grouping in the UI (e.g. "Outage", "Poison", "Noise").</summary>
    public required string Category { get; init; }

    /// <summary>Whether the scenario is currently emitting load.</summary>
    public bool Running { get; init; }

    /// <summary>Current target rate in messages/second (0 if idle).</summary>
    public double CurrentRate { get; init; }

    /// <summary>Messages actually sent per second since the scenario started (0 if idle).</summary>
    public double AchievedRate { get; init; }

    /// <summary>Messages sent by the current run (0 if idle).</summary>
    public long MessagesSent { get; init; }

    /// <summary>Sends that failed in the current run (0 if idle). Non-zero usually means the
    /// transport/broker is unreachable; see logs (Warning level) for details.</summary>
    public long SendsFailed { get; init; }

    /// <summary>Errors emitted by this scenario since process start.</summary>
    public long ErrorsSent { get; init; }

    /// <summary>Default recommended rate in messages/second.</summary>
    public double DefaultRate { get; init; }

    /// <summary>Seconds between sends for a scenario paced by an interval instead of a rate, otherwise null. The UI shows an interval field for it instead of a rate field.</summary>
    public double? DefaultIntervalSeconds { get; init; }

    /// <summary>Seconds the scenario runs when the start request gives no duration, otherwise null.</summary>
    public double? DefaultDurationSeconds { get; init; }

    /// <summary>Optional cooldown duration between failure bursts (ISO 8601 duration, null = continuous).</summary>
    public string? Cooldown { get; init; }
}