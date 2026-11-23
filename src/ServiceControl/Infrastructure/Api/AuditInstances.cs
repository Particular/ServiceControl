namespace ServiceControl.Infrastructure.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Federation.Members;
using Persistence;

/// <summary>
/// The audit instances this primary instance owns, for work outside an API request that reads them directly,
/// such as the licensing component's throughput collection. Audit instances of other federated primaries are excluded.
/// </summary>
interface IAuditInstances
{
    /// <summary>
    /// Sends a GET for <paramref name="target"/>, relative to the audit API root, to every owned audit instance.
    /// </summary>
    Task<AuditInstanceResponse[]> Get(string target, CancellationToken cancellationToken = default);
}

/// <summary>
/// One audit instance's answer. <see cref="Status"/> is 0 when no HTTP response was received.
/// </summary>
sealed record AuditInstanceResponse(Uri ApiRoot, int Status, AuditInstanceFailure? Failure, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public bool IsSuccess => Failure == null && Status is >= 200 and < 300;

    public bool IsNotFound => Status == 404;

    /// <summary>
    /// The address without <c>api/</c>, as RemoteInstances lists it.
    /// </summary>
    public string Address => new Uri(ApiRoot, "..").ToString();

    public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

enum AuditInstanceFailure
{
    /// <summary>
    /// Not reached, or skipped because it was not reachable.
    /// </summary>
    Unavailable,

    /// <summary>
    /// Did not answer within the query time limit, or reported that its own query timed out.
    /// </summary>
    Timeout,

    /// <summary>
    /// Answered with a server error.
    /// </summary>
    Error
}

class FederatedAuditInstances(MemberRegistry registry, MemberGateway gateway, PersistenceSettings persistenceSettings) : IAuditInstances
{
    public async Task<AuditInstanceResponse[]> Get(string target, CancellationToken cancellationToken = default)
    {
        var responses = await gateway.SendAll(
            registry.Serving(Surface.Audit).Where(member => member.IsOwned),
            Surface.Audit,
            new MemberRequest(HttpMethod.Get, target, Authorization: null, Timeout: persistenceSettings.QueryTimeout),
            cancellationToken);

        return [.. responses.Select(response => new AuditInstanceResponse(
            response.Member.BaseUri(Surface.Audit)!,
            response.Status,
            response.Failure switch
            {
                null => null,
                FailureReason.Unavailable => AuditInstanceFailure.Unavailable,
                FailureReason.Timeout => AuditInstanceFailure.Timeout,
                FailureReason.Error => AuditInstanceFailure.Error,
                _ => AuditInstanceFailure.Error
            },
            response.Headers,
            response.Body))];
    }
}
