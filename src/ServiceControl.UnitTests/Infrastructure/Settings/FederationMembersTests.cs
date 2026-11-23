namespace ServiceControl.UnitTests.Infrastructure.Settings
{
    using System.Linq;
    using NUnit.Framework;
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Federation.Configuration;

    [TestFixture]
    class FederationMembersTests
    {
        [Test]
        public void This_instance_leads_and_remote_instances_are_audit_members()
        {
            var settings = new Settings
            {
                FederatedInstances = [],
                RemoteInstances = [new RemoteInstanceSetting("http://audit-1:44444/api/"), new RemoteInstanceSetting("http://audit-2:44444/api")]
            };

            var members = settings.CreateFederationSettings().Members;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(members.Select(m => (m.Key, m.Type, m.Local, m.Owned, m.PrimaryUrl)), Is.EqualTo(new[]
                {
                    ("local", MemberType.Primary, true, false, FederationSettings.DefaultLocalPrimaryUrl),
                    ("audit-1-44444", MemberType.Audit, false, true, "http://audit-1:44444/api/"),
                    ("audit-2-44444", MemberType.Audit, false, true, "http://audit-2:44444/api/")
                }));
                Assert.That(settings.CreateFederationSettings().Validate, Throws.Nothing);
            }
        }

        [Test]
        public void Federated_instances_follow_this_instance()
        {
            var settings = new Settings
            {
                FederatedInstances = FederationSettings.ParseMembers("""[{ "key": "us", "api_uri": "http://sc-us:33333/api/instance/" }]"""),
                RemoteInstances = [new RemoteInstanceSetting("http://audit-1:44444/api/")]
            };

            Assert.That(settings.CreateFederationSettings().Members.Select(m => m.Key), Is.EqualTo(new[] { "local", "us", "audit-1-44444" }));
        }

        [Test]
        public void Federated_audit_instances_are_owned_only_when_marked()
        {
            var settings = new Settings
            {
                FederatedInstances = FederationSettings.ParseMembers("""
                    [
                      { "key": "own", "api_uri": "http://audit-1:44444/api/", "type": "audit", "owned": true },
                      { "key": "other", "api_uri": "http://audit-2:44444/api/", "type": "audit" }
                    ]
                    """),
                RemoteInstances = []
            };

            Assert.That(settings.CreateFederationSettings().Members.Where(m => m.Owned).Select(m => m.Key), Is.EqualTo(new[] { "own" }));
        }

        [Test]
        public void A_remote_instance_listed_twice_is_one_audit_member()
        {
            var settings = new Settings
            {
                FederatedInstances = [],
                RemoteInstances = [new RemoteInstanceSetting("http://audit-1:44444/api/"), new RemoteInstanceSetting("http://AUDIT-1:44444/api")]
            };

            Assert.That(settings.CreateFederationSettings().Members.Select(m => m.Key), Is.EqualTo(new[] { "local", "audit-1-44444" }));
        }

        [Test]
        public void A_local_federated_instance_replaces_the_default_one()
        {
            var settings = new Settings
            {
                FederatedInstances = FederationSettings.ParseMembers("""[{ "key": "us", "api_uri": "http://sc-us:33333/api/instance/" }, { "key": "eu", "local": true }]"""),
                RemoteInstances = []
            };

            Assert.That(settings.CreateFederationSettings().Members.Select(m => m.Key), Is.EqualTo(new[] { "us", "eu" }), "the configured order decides the lead member");
        }
    }
}
