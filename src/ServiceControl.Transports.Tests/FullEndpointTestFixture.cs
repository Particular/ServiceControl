namespace ServiceControl.Transport.Tests
{
    using System;
    using System.Collections.Concurrent;
    using System.Linq;
    using System.Threading.Tasks;
    using NServiceBus.AcceptanceTesting.Customization;
    using NUnit.Framework;
    using ServiceControl.Infrastructure;

    [TestFixture]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    abstract class FullEndpointTestFixture
    {
        [SetUp]
        public virtual async Task Setup()
        {
            LoggerUtil.ActiveLoggers = Loggers.Test;
            configuration = new TransportTestsConfiguration();
            endpointNameSuffixes[TestContext.CurrentContext.Test.ID] = $"-{System.IO.Path.GetRandomFileName().Replace(".", string.Empty)}";

            // The convention is static, so it reads the suffix of the running test rather than capturing one; fixtures run in parallel
            Conventions.EndpointNamingConvention = NameEndpoint;

            await configuration.Configure();
        }

        static string NameEndpoint(Type endpointBuilderType)
        {
            var classAndEndpoint = endpointBuilderType.FullName.Split('.').Last();

            var endpointBuilder = classAndEndpoint.Split('+').Last();

            return endpointBuilder + endpointNameSuffixes[TestContext.CurrentContext.Test.ID];
        }

        [TearDown]
        public virtual async Task Cleanup()
        {
            endpointNameSuffixes.TryRemove(TestContext.CurrentContext.Test.ID, out _);

            if (configuration != null)
            {
                await configuration.Cleanup();
            }
        }

        protected TransportTestsConfiguration configuration;

        static readonly ConcurrentDictionary<string, string> endpointNameSuffixes = new();
    }
}