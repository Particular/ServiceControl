namespace ServiceControl.UnitTests.Infrastructure.Api;

using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using ServiceControl.Federation.Configuration;
using ServiceControl.Federation.Members;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Persistence;

[TestFixture]
class FederatedAuditInstancesTests
{
    [Test]
    public async Task Only_owned_audit_instances_are_read()
    {
        var settings = new FederationSettings
        {
            Members =
            [
                new MemberSettings { Key = "local", Local = true, PrimaryUrl = FederationSettings.DefaultLocalPrimaryUrl },
                new MemberSettings { Key = "other-primary", PrimaryUrl = "http://sc-other:33333/api/" },
                FederationSettings.AuditMember("http://audit-remote:44444/api/"),
                new MemberSettings { Key = "owned", Type = MemberType.Audit, Owned = true, PrimaryUrl = "http://audit-owned:44444/api/" },
                new MemberSettings { Key = "other-audit", Type = MemberType.Audit, PrimaryUrl = "http://audit-other:44444/api/" }
            ]
        };
        var handler = new RecordingHandler();
        var gateway = new MemberGateway(new SingleClientFactory(handler), settings, NullLogger<MemberGateway>.Instance);
        var auditInstances = new FederatedAuditInstances(new MemberRegistry(settings), gateway, new TestPersistenceSettings());

        var responses = await auditInstances.Get("configuration");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(responses.Select(r => r.Address), Is.EquivalentTo(new[] { "http://audit-remote:44444/", "http://audit-owned:44444/" }));
            Assert.That(handler.Requested.Select(uri => uri.Host), Is.EquivalentTo(new[] { "audit-remote", "audit-owned" }), "another installation's audit instances must not count toward this usage report");
        }
    }

    sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentBag<System.Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
        {
            Requested.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    sealed class TestPersistenceSettings : PersistenceSettings;
}
