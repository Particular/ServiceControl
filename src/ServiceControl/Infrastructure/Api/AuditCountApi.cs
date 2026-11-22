namespace ServiceControl.Infrastructure.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Api;
using ServiceControl.Api.Contracts;
using WebApi;

class AuditCountApi(IAuditInstances auditInstances) : IAuditCountApi
{
    public async Task<IList<AuditCount>> GetEndpointAuditCounts(string endpoint, CancellationToken cancellationToken = default)
    {
        var responses = await auditInstances.Get($"endpoints/{Uri.EscapeDataString(endpoint)}/audit-count", cancellationToken);

        // A sum that is missing an instance is not that endpoint's throughput. Recorded as such, the day would
        // be under-counted for good; failing leaves it to be collected on the next run.
        var missing = responses.Where(response => !response.IsSuccess && !response.IsNotFound).ToList();
        if (missing.Count > 0)
        {
            var message = $"The audit counts for endpoint '{endpoint}' are incomplete: {string.Join(", ", missing.Select(Describe))}";

            throw missing.Any(response => response.Failure == AuditInstanceFailure.Timeout)
                ? new TimeoutException(message)
                : new InvalidOperationException(message);
        }

        return responses
            .Where(response => response.IsSuccess)
            .SelectMany(response => JsonSerializer.Deserialize<List<AuditCount>>(response.Body, SerializerOptions.Default) ?? [])
            .GroupBy(count => count.UtcDate)
            .Select(day => new AuditCount { UtcDate = day.Key, Count = day.Sum(count => count.Count) })
            .OrderBy(count => count.UtcDate)
            .ToList();
    }

    static string Describe(AuditInstanceResponse response) => $"{response.ApiRoot} {response.Failure switch
    {
        AuditInstanceFailure.Timeout => "timed out",
        AuditInstanceFailure.Unavailable => "is unavailable",
        AuditInstanceFailure.Error => "failed",
        null => $"answered {response.Status}",
        _ => "failed"
    }}";
}
