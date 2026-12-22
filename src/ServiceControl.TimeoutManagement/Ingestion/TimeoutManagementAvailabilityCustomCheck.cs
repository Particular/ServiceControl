namespace ServiceControl.TimeoutManagement.Ingestion;

using System;
using System.Threading;
using System.Threading.Tasks;
using NServiceBus.CustomChecks;

/// <summary>
/// Fails while an enabled timeout component cannot receive timeout events, so ServicePulse tells operators why. The primary keeps running
/// without the component, which is optional there, and this check is how an operator learns of it. One id covers both ways the component can be unavailable:
/// the host did not activate it, or its receiver is not running.
/// </summary>
sealed class TimeoutManagementAvailabilityCustomCheck : CustomCheck
{
    public const string CheckId = "TimeoutManagement.Availability";

    TimeoutManagementAvailabilityCustomCheck(Func<string?> getFailure)
        : base(CheckId, "Timeout management", TimeSpan.FromMinutes(1)) => this.getFailure = getFailure;

    public static TimeoutManagementAvailabilityCustomCheck ForReceiver(TimeoutIngestionState state, string queue) =>
        new(() => state.LastFailure is { } failure
            ? $"Timeout events are not being received on queue '{queue}': {failure}"
            : null);

    public static TimeoutManagementAvailabilityCustomCheck ForInactiveComponent(string? reason) =>
        new(() => reason is null ? null : $"Timeout management is inactive: {reason}. Timeout events are not received and /api/timeouts is not served. Restart ServiceControl after the cause is resolved.");

    public override Task<CheckResult> PerformCheck(CancellationToken cancellationToken = default) =>
        Task.FromResult(getFailure() is { } failure ? CheckResult.Failed(failure) : CheckResult.Pass);

    readonly Func<string?> getFailure;
}
