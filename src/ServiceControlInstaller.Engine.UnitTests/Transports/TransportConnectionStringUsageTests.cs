namespace ServiceControlInstaller.Engine.UnitTests.Transports
{
    using System.Linq;
    using Engine.Instances;
    using NUnit.Framework;

    [TestFixture]
    public class TransportConnectionStringUsageTests
    {
        [Test]
        public void Every_transport_declares_its_connection_string_usage()
        {
            var undeclared = ServiceControlCoreTransports.GetAllTransports()
                .Where(t => t.ConnectionStringUsage is null)
                .Select(t => t.Name)
                .ToArray();

            Assert.That(undeclared, Is.Empty, "Set ConnectionStringUsage in the transport.manifest of these transports");
        }

        [TestCase("MSMQ", false, false)]
        [TestCase("GooglePubSub", true, false)]
        [TestCase("SQLServer", true, true)]
        public void Connection_string_usage_decides_whether_a_connection_string_is_used_and_required(string transportName, bool usesConnectionString, bool requiresConnectionString)
        {
            var transport = ServiceControlCoreTransports.Find(transportName);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(transport.UsesConnectionString, Is.EqualTo(usesConnectionString));
                Assert.That(transport.RequiresConnectionString, Is.EqualTo(requiresConnectionString));
            }
        }
    }
}
