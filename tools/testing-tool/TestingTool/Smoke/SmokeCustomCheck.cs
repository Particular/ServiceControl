using NServiceBus.CustomChecks;

namespace TestingTool.Smoke;

/// <summary>Tells the <see cref="SmokeCustomCheck"/> of one run whether to fail. It starts failing and the smoke check switches it to passing.</summary>
public sealed class SmokeCustomCheckState(string checkId)
{
    volatile bool failing = true;

    public string CheckId { get; } = checkId;

    public string FailureReason => $"Smoke check {CheckId} fails on purpose";

    public bool IsFailing => failing;

    public void Pass() => failing = false;
}

/// <summary>A real NServiceBus.CustomChecks check that the plugin runs every <see cref="RepeatAfter"/> and reports to ServiceControl.</summary>
public sealed class SmokeCustomCheck(SmokeCustomCheckState state)
    : CustomCheck(state.CheckId, "Smoke", RepeatAfter)
{
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan ReportTimeToLive = 4 * RepeatAfter;

    public override Task<CheckResult> PerformCheck(CancellationToken cancellationToken = default) =>
        Task.FromResult(state.IsFailing ? CheckResult.Failed(state.FailureReason) : CheckResult.Pass);
}
