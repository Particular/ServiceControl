namespace ServiceControl.Infrastructure.Api;

using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Federation.Members;
using Persistence;

/// <summary>
/// The federated audit instances, for work outside an API request that reads them directly, such as the
/// licensing component's throughput collection.
/// </summary>
interface IAuditInstances
{
    /// <summary>
    /// Sends a GET for <paramref name="target"/>, relative to the audit API root, to every audit instance.
    /// </summary>
    Task<MemberResponse[]> Get(string target, CancellationToken cancellationToken = default);
}

class FederatedAuditInstances(MemberRegistry registry, MemberGateway gateway, PersistenceSettings persistenceSettings) : IAuditInstances
{
    public Task<MemberResponse[]> Get(string target, CancellationToken cancellationToken = default) =>
        gateway.SendAll(
            registry.Serving(Surface.Audit),
            Surface.Audit,
            new MemberRequest(HttpMethod.Get, target, Authorization: null, Timeout: persistenceSettings.QueryTimeout),
            cancellationToken);
}
