using TestingTool.Scenarios;

namespace TestingTool.SagaTimeouts;

/// <summary>
/// The saga timeouts scenario: one saga instance per interval, each with one managed timeout. The scenario itself is run
/// by <see cref="SagaTimeoutsRun"/>, not by the rate loop of <see cref="ScenarioRunner"/>.
/// </summary>
public sealed class SagaTimeoutsScenario(string shardId) : ScenarioBase(shardId)
{
    public const string ScenarioName = "saga-timeouts";

    public override string Name => ScenarioName;

    public override string Description =>
        "Starts one saga per interval, each with one managed timeout. The first saga and every third one after it is Manual: its timeout is due in 5 minutes and nothing touches it, so you can act on it in ServicePulse. " +
        "The others are Quick: due in 90 seconds, and on the next tick the saga leaves its timeout alone, reschedules it to about 2 minutes from then, or cancels it. " +
        "Stop ends the sends, not the endpoint: outstanding timeouts still fire and can still be managed until the tool shuts down. Needs a ServiceControl primary with timeout management enabled; see the README.";

    public override string Category => "Saga timeouts";

    public override TimeSpan? DefaultInterval => SagaTimeoutsDefaults.Interval;

    public override TimeSpan? DefaultDuration => SagaTimeoutsDefaults.Duration;

    public override double DefaultRate => 1 / SagaTimeoutsDefaults.Interval.TotalSeconds;

    public override bool ShouldFail(string messageId) => false;

    public override Exception CreateException() => throw new NotSupportedException("The saga timeouts scenario sends no failing messages.");
}

/// <summary>The values the scenario uses. The interval and the duration can be set when it starts; the lifetimes stay fixed until they have been tried in ServicePulse.</summary>
public static class SagaTimeoutsDefaults
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ManualLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan QuickLifetime = TimeSpan.FromSeconds(90);

    /// <summary>How far from the mutation a rescheduled Quick timeout is due.</summary>
    public static readonly TimeSpan RescheduleDelay = TimeSpan.FromMinutes(2);

    /// <summary>The first saga and every third one after it is Manual.</summary>
    public const int ManualEvery = 3;
}
