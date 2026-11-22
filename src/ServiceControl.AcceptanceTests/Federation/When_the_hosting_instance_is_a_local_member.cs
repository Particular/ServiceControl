namespace ServiceControl.AcceptanceTests.Federation
{
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Threading.Tasks;
    using AcceptanceTesting;
    using NServiceBus.AcceptanceTesting;
    using NUnit.Framework;
    using ServiceControl.Federation.Configuration;

    /// <summary>
    /// The federation calls the hosting primary in process. These requests re-enter the real
    /// ServiceControl pipeline, so they show that routing, authorization and the response headers
    /// the federation reads still work after the capture point.
    /// </summary>
    class When_the_hosting_instance_is_a_local_member : AcceptanceTest
    {
        [SetUp]
        public void FederateTheHostingInstance() =>
            SetSettings = settings =>
            {
                settings.EnableFederation = true;
                settings.FederatedInstances = FederationSettings.ParseMembers("""[{ "key": "local", "local": true }]""");
            };

        [Test]
        public async Task Failed_message_pages_are_answered_by_the_local_controllers()
        {
            HttpResponseMessage response = null;

            await Define<ScenarioContext>()
                .Done(async _ =>
                {
                    response = await this.GetRaw("/api/errors");
                    return true;
                })
                .Run();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
                Assert.That(response.Headers.GetValues("Total-Count").Single(), Is.EqualTo("0"));
            }
        }

        [Test]
        public async Task The_root_document_comes_from_the_local_controllers()
        {
            HttpResponseMessage response = null;

            await Define<ScenarioContext>()
                .Done(async _ =>
                {
                    response = await this.GetRaw("/api/");
                    return true;
                })
                .Run();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
                Assert.That(response.Headers.Contains("X-Particular-Version"), Is.True);
            }
        }

        [Test]
        public async Task The_instance_api_stays_reachable_for_other_federations()
        {
            HttpResponseMessage response = null;

            await Define<ScenarioContext>()
                .Done(async _ =>
                {
                    response = await this.GetRaw("/api/instance/errors");
                    return true;
                })
                .Run();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
                Assert.That(response.Headers.Contains("X-Particular-Incomplete-Results"), Is.False, "answered by the controller, not the federation");
            }
        }
    }
}
