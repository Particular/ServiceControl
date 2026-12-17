namespace ServiceControl.TimeoutManagement.Ingestion;

using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>Reports whether the receiver runs. Parked messages degrade the result, because they do not stop the host from working.</summary>
sealed class TimeoutManagementHealthCheck(TimeoutIngestionState state, IParkedMessageStore parkedStore) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var failure = state.LastFailure;

        if (failure is not null)
        {
            return HealthCheckResult.Unhealthy(failure);
        }

        var parked = await parkedStore.GetSummary(cancellationToken).ConfigureAwait(false);

        return parked.Count > 0
            ? HealthCheckResult.Degraded($"{parked.Count} timeout messages are parked until ServiceControl is upgraded")
            : HealthCheckResult.Healthy("Ingesting timeout events");
    }
}
