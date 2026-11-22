namespace ServiceControl.UnitTests.Operations;

using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Federation.Configuration;
using ServiceControl.Federation.Members;
using ServiceControl.Operations;

[TestFixture]
class CheckRemotesTests
{
    [Test]
    public async Task Passes_while_every_federated_instance_is_reachable()
    {
        var registry = Registry();

        var result = await new CheckRemotes(registry).PerformCheck();

        Assert.That(result.HasFailed, Is.False);
    }

    [Test]
    public async Task Names_the_instances_the_health_probes_cannot_reach()
    {
        var registry = Registry();
        registry.Find("audit-1-44444")!.MarkUnavailable(Surface.Audit, true);

        var result = await new CheckRemotes(registry).PerformCheck();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasFailed, Is.True);
            Assert.That(result.FailureReason, Does.Contain("http://audit-1:44444/api/"));
            Assert.That(result.FailureReason, Does.Not.Contain("audit-2"));
        }
    }

    static MemberRegistry Registry() => new(new FederationSettings
    {
        Members =
        [
            new MemberSettings { Key = "local", Local = true, PrimaryUrl = FederationSettings.DefaultLocalPrimaryUrl },
            FederationSettings.AuditMember("http://audit-1:44444/api/"),
            FederationSettings.AuditMember("http://audit-2:44444/api/")
        ]
    });
}
