namespace ServiceControl
{
    using System.Threading.Tasks;
    using NUnit.Framework;
    using Persistence.Tests;

    [SetUpFixture]
    public class StopSharedDatabase
    {
        [OneTimeTearDown]
        public static async Task Teardown() => await SharedEmbeddedServer.Stop();
    }
}