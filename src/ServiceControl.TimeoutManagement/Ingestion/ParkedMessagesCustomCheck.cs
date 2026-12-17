namespace ServiceControl.TimeoutManagement.Ingestion;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NServiceBus.CustomChecks;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Protocol;

/// <summary>
/// Fails while messages are parked, so ServicePulse tells operators that ServiceControl needs an upgrade. An endpoint that is
/// only ahead by a minor version, and whose messages are all processed, does not park anything and does not fail the check.
/// </summary>
sealed class ParkedMessagesCustomCheck(IParkedMessageStore parkedStore)
    : CustomCheck("TimeoutManagement.ParkedMessages", "Timeout management", TimeSpan.FromMinutes(1))
{
    public override async Task<CheckResult> PerformCheck(CancellationToken cancellationToken = default)
    {
        var summary = await parkedStore.GetSummary(cancellationToken).ConfigureAwait(false);

        if (summary.Count == 0)
        {
            return CheckResult.Pass;
        }

        return CheckResult.Failed(Describe(summary));
    }

    internal static string Describe(ParkedSummary summary)
    {
        var senders = string.Join(
            ", ",
            summary.Endpoints
                .OrderByDescending(e => e.Count)
                .Take(10)
                .Select(e => $"{e.EndpointName ?? "unknown endpoint"} ({e.Protocol}, {e.Count} messages)"));

        var text = $"{summary.Count} timeout messages from endpoints that speak a newer saga timeout protocol are parked and not applied: {senders}. " +
                   $"This ServiceControl speaks {SagaTimeoutsProtocol.Format(SagaTimeoutsProtocol.Latest)}. " +
                   "Upgrade ServiceControl to a version that speaks the protocol, and the parked messages are applied when it starts. See the saga timeout protocol compatibility table in the ServiceControl documentation.";

        return summary.DroppedTotal > 0
            ? $"{text} {summary.DroppedTotal} older parked messages were dropped because the parking limits were exceeded."
            : text;
    }
}
