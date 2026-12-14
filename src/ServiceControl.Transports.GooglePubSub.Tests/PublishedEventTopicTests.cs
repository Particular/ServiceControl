namespace ServiceControl.Transport.Tests;

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NServiceBus.Routing;
using NServiceBus.Transport;
using NUnit.Framework;
using Transports;

[TestFixture]
class PublishedEventTopicTests
{
    [SetUp]
    public async Task Setup()
    {
        configuration = new TransportTestsConfiguration();
        await configuration.Configure();

        // A prefix per test keeps topics created by earlier runs from hiding a missing topic
        var builder = new DbConnectionStringBuilder { ConnectionString = configuration.ConnectionString };
        var prefix = builder.TryGetValue("ResourceNamePrefix", out var existing) ? (string)existing : "";
        builder["ResourceNamePrefix"] = $"{prefix}t{Path.GetRandomFileName().Replace(".", string.Empty)}-";
        connectionString = builder.ConnectionString;
    }

    [Test]
    public async Task Should_publish_events_declared_at_setup_without_installers()
    {
        var transportSettings = CreateTransportSettings();

        Assert.ThrowsAsync<InvalidOperationException>(() => Publish(transportSettings, CancellationToken.None), "Publishing before setup should find no topic, or this test proves nothing");

        await configuration.TransportCustomization.ProvisionQueues(CreateTransportSettings(), []);

        Assert.DoesNotThrowAsync(() => Publish(transportSettings, CancellationToken.None));
    }

    TransportSettings CreateTransportSettings() => new()
    {
        ConnectionString = connectionString,
        EndpointName = "published-events",
        MaxConcurrency = 1,
        EventTypesPublished = new HashSet<Type> { typeof(PublishedEventTopicTestEvent) }
    };

    async Task Publish(TransportSettings transportSettings, CancellationToken cancellationToken)
    {
        var infrastructure = await configuration.TransportCustomization.CreateTransportInfrastructure("published-events", transportSettings, cancellationToken: cancellationToken);
        try
        {
            var operation = new TransportOperation(
                new OutgoingMessage(Guid.NewGuid().ToString(), [], "{}"u8.ToArray()),
                new MulticastAddressTag(typeof(PublishedEventTopicTestEvent)));

            await infrastructure.Dispatcher.Dispatch(new TransportOperations(operation), new TransportTransaction(), cancellationToken);
        }
        finally
        {
            await infrastructure.Shutdown(cancellationToken);
        }
    }

    TransportTestsConfiguration configuration;
    string connectionString;
}

public class PublishedEventTopicTestEvent;