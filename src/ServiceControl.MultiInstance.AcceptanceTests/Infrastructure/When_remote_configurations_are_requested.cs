namespace ServiceControl.MultiInstance.AcceptanceTests.Infrastructure
{
    using System.Text.Json.Nodes;
    using System.Threading.Tasks;
    using AcceptanceTesting;
    using NServiceBus.AcceptanceTesting;
    using NUnit.Framework;
    using TestSupport;

    class When_remote_configurations_are_requested : AcceptanceTest
    {
        [Test]
        public async Task Should_describe_the_audit_instance()
        {
            JsonArray remotes = null;

            await Define<ScenarioContext>()
                .Done(async _ =>
                {
                    var result = await this.TryGet<JsonArray>("/api/configuration/remotes", instanceName: ServiceControlInstanceName);
                    remotes = result.Item;
                    return result.HasResult;
                })
                .Run();

            string auditRootUrl = SettingsPerInstance[ServiceControlAuditInstanceName].RootUrl;
            string auditInstanceName = SettingsPerInstance[ServiceControlAuditInstanceName].InstanceName;

            Assert.That(remotes, Has.Count.EqualTo(1));
            var audit = remotes[0];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(audit["api_uri"].GetValue<string>(), Is.EqualTo(auditRootUrl), "the address as RemoteInstances lists it");
                Assert.That(audit["status"].GetValue<string>(), Is.EqualTo("online"));
                Assert.That(audit["version"].GetValue<string>(), Does.Match(@"^\d+\.\d+\.\d+(-[\w\d\.\-]+)?$"));
                Assert.That(audit["configuration"]?.ToString(), Does.Contain(auditInstanceName));
            }
        }
    }
}
