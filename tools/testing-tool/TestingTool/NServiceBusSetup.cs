using System.Data.Common;
using Amazon;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using NServiceBus;
using NServiceBus.Configuration.AdvancedExtensibility;
using NServiceBus.Features;
using NServiceBus.Transport;
using Npgsql;
using TestingTool.Auditing;
using TestingTool.Smoke;

namespace TestingTool;

/// <summary>
/// Extension method to configure the NServiceBus endpoint using the NServiceBus 10
/// <c>AddNServiceBusEndpoint</c> DI-integrated approach. The endpoint lifecycle is managed by
/// the ASP.NET Core host — no manual <c>Endpoint.Start</c>/<c>Endpoint.Stop</c> needed.
/// </summary>
public static class NServiceBusEndpointExtensions
{
    /// <summary>
    /// Registers the NServiceBus load-generation endpoint. The transport is chosen from the
    /// <c>transport</c> connection string (<c>ConnectionStrings__transport</c>, injected by the
    /// Aspire AppHost to match the ServiceControl platform transport):
    /// <list type="bullet">
    /// <item>starts with <c>amqp:</c> or <c>amqps:</c> — RabbitMQ, quorum queues with conventional routing</item>
    /// <item>a connection string with an <c>Endpoint=sb://</c> entry — Azure Service Bus, default topic topology</item>
    /// <item>a SQL Server connection string naming a database (<c>Initial Catalog</c>/<c>Database</c>) — SQL Server</item>
    /// <item>a PostgreSQL connection string naming a <c>Host</c> — PostgreSQL (password sign-in)</item>
    /// <item><c>Region=...</c>, optionally with <c>QueueNamePrefix</c> and <c>TopicNamePrefix</c> — Amazon SQS, credentials from the AWS default chain</item>
    /// <item><c>ProjectId=...</c>, optionally with <c>ResourceNamePrefix</c> — Google Cloud Pub/Sub, credentials from Application Default Credentials</item>
    /// <item>not set or empty — Learning transport, for local standalone runs; an error when <c>TestingTool:RequireTransport</c> is true</item>
    /// </list>
    /// Any other value throws, so a mistyped connection string can't silently send load to a
    /// Learning transport folder that ServiceControl never reads. The selected transport is
    /// registered as <see cref="SelectedTransport"/> so the host can log it at startup.
    /// Failed messages are routed to the ServiceControl error queue.
    /// </summary>
    public static IServiceCollection AddTestingToolEndpoint(this IServiceCollection services, TestingToolOptions options, IConfiguration configuration)
    {
        var config = new EndpointConfiguration(LoadEndpointName);

        var selectedTransport = ConfigureTransport(config, configuration);
        services.AddSingleton(selectedTransport);
        services.AddSingleton(new SmokeEndpointIdentity(LoadEndpointName));

        // Route failures to the ServiceControl error queue.
        config.SendFailedMessagesTo(options.ErrorQueueName);
        config.AuditProcessedMessagesTo(options.AuditQueueName);

        // Lets the direct audit-queue writer replace the wire message after serialization, which is
        // the only stage late enough to control NServiceBus.EnclosedMessageTypes and the timestamps.
        config.Pipeline.Register(new RawAuditPayloadBehavior(), "Applies raw audit envelopes from the direct audit-queue writer");
        config.SendHeartbeatTo(options.ServiceControlInputQueue);

        // enable metrics
        var metrics = config.EnableMetrics();
        metrics.SendMetricDataToServiceControl(
            serviceControlMetricsAddress: options.MonitoringQueueName,
            interval: TimeSpan.FromSeconds(2)
        );

        // Simplified serializer; the testing tool generates volume, not complex payloads.
        config.UseSerialization<SystemJsonSerializer>();

        // Disable immediate retries to make error groups cleaner; deferred retries are handled
        // by ServiceControl's retry mechanism.
        var recoverability = config.Recoverability();
        recoverability.Immediate(im => im.NumberOfRetries(0));
        recoverability.Delayed(d => d.NumberOfRetries(0));

        // Smoke checks: a saga with saga auditing, SmokeMessage failures grouped per check, and the
        // ServiceControl integration events, subscribed explicitly while a smoke check needs them.
        config.UsePersistence<LearningPersistence>().SagaStorageDirectory(Path.Combine(Path.GetTempPath(), "TestingTool.Sagas"));
        config.AuditSagaStateChanges(options.AuditQueueName);
        recoverability.Failed(failed => failed.HeaderCustomization(SmokeHeaders.CustomizeFailure));
        config.DisableFeature<AutoSubscribe>();
        config.Conventions().DefiningEventsAs(type =>
            typeof(IEvent).IsAssignableFrom(type) || type.Namespace?.StartsWith("ServiceControl.Contracts", StringComparison.Ordinal) == true);

        config.EnableInstallers();

        services.AddNServiceBusEndpoint(config);
        return services;
    }

    public const string LoadEndpointName = "TestingTool.Load";

    /// <summary>
    /// Selects the transport from the <c>transport</c> connection string, as documented on
    /// <see cref="AddTestingToolEndpoint"/>. The smoke tests call it for their own endpoints too, so they
    /// share the transport and topology of the load endpoint.
    /// </summary>
    public static SelectedTransport ConfigureTransport(EndpointConfiguration config, IConfiguration configuration, bool useOutbox = false)
    {
        var transportConnectionString = configuration.GetConnectionString("transport");
        string transportName;
        if (string.IsNullOrWhiteSpace(transportConnectionString))
        {
            // Strict mode stops a container test from sending to a Learning folder that no container reads.
            if (configuration.GetValue<bool>("TestingTool:RequireTransport"))
            {
                throw new InvalidOperationException("TestingTool:RequireTransport is set, but the 'transport' connection string (ConnectionStrings__transport) is empty, which would fall back to the Learning transport.");
            }

            transportName = "Learning";
            config.UseTransport<LearningTransport>();
        }
        else if (transportConnectionString.StartsWith("amqp:", StringComparison.OrdinalIgnoreCase)
                 || transportConnectionString.StartsWith("amqps:", StringComparison.OrdinalIgnoreCase))
        {
            transportName = "RabbitMQ";
            var transport = config.UseTransport<RabbitMQTransport>();
            transport.UseConventionalRoutingTopology(QueueType.Quorum);
            transport.ConnectionString(transportConnectionString);
        }
        else if (IsAzureServiceBusConnectionString(transportConnectionString))
        {
            transportName = "AzureServiceBus";
            var transport = new AzureServiceBusTransport(transportConnectionString, TopicTopology.Default);
            if (useOutbox)
            {
                transport.TransportTransactionMode = TransportTransactionMode.ReceiveOnly;
            }

            config.UseTransport(transport);
        }
        else if (IsSqlServerConnectionString(transportConnectionString))
        {
            transportName = "SqlServer";
            var transport = new SqlServerTransport(transportConnectionString);
            if (useOutbox)
            {
                transport.TransportTransactionMode = TransportTransactionMode.ReceiveOnly;
            }

            config.UseTransport(transport);
        }
        else if (IsPostgreSqlConnectionString(transportConnectionString))
        {
            transportName = "PostgreSql";
            var transport = new PostgreSqlTransport(transportConnectionString);
            if (useOutbox)
            {
                transport.TransportTransactionMode = TransportTransactionMode.ReceiveOnly;
            }

            config.UseTransport(transport);
        }
        else if (TryParseSqsConnectionString(transportConnectionString, out var sqs))
        {
            transportName = "AmazonSqs";
            // Credentials come from the AWS default chain, never from the connection string.
            var transport = new SqsTransport(
                new AmazonSQSClient(RegionEndpoint.GetBySystemName(sqs.Region)),
                new AmazonSimpleNotificationServiceClient(RegionEndpoint.GetBySystemName(sqs.Region)));
            if (!string.IsNullOrEmpty(sqs.QueueNamePrefix))
            {
                transport.QueueNamePrefix = sqs.QueueNamePrefix;
            }

            if (!string.IsNullOrEmpty(sqs.TopicNamePrefix))
            {
                transport.TopicNamePrefix = sqs.TopicNamePrefix;
            }

            config.UseTransport(transport);
        }
        else if (TryParseGooglePubSubConnectionString(transportConnectionString, out var pubSub))
        {
            transportName = "GooglePubSub";
            // Credentials come from Application Default Credentials, never from the connection string.
            config.UseTransport(new GooglePubSubTransport(new GooglePubSubTransportOptions
            {
                ProjectId = pubSub.ProjectId,
                ResourceNamePrefix = pubSub.ResourceNamePrefix
            }));
        }
        else
        {
            throw new InvalidOperationException(
                "Unrecognised 'transport' connection string (ConnectionStrings__transport). Expected an " +
                "amqp:// or amqps:// URI for RabbitMQ, an Endpoint=sb://... connection string for Azure Service Bus, or a SQL Server connection string with " +
                "Initial Catalog/Database for SQL Server, a PostgreSQL connection string with Host for PostgreSQL, Region=...[;QueueNamePrefix=...][;TopicNamePrefix=...] for Amazon SQS, or ProjectId=...[;ResourceNamePrefix=...] for Google Cloud Pub/Sub. Leave it unset to use the Learning transport.");
        }

        return new SelectedTransport(transportName, config.GetSettings().Get<TransportDefinition>().SupportsDelayedDelivery);
    }

    static bool IsAzureServiceBusConnectionString(string connectionString)
    {
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            return builder.TryGetValue("Endpoint", out var endpoint)
                   && endpoint.ToString()!.StartsWith("sb://", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    static bool IsPostgreSqlConnectionString(string connectionString)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(new NpgsqlConnectionStringBuilder(connectionString).Host);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    static bool TryParseSqsConnectionString(string connectionString, out (string Region, string? QueueNamePrefix, string? TopicNamePrefix) sqs)
    {
        sqs = default;
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            if (!builder.TryGetValue("Region", out var region) || string.IsNullOrWhiteSpace(region.ToString()))
            {
                return false;
            }

            sqs = (region.ToString()!, builder.TryGetValue("QueueNamePrefix", out var q) ? q.ToString() : null, builder.TryGetValue("TopicNamePrefix", out var t) ? t.ToString() : null);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    static bool TryParseGooglePubSubConnectionString(string connectionString, out (string ProjectId, string? ResourceNamePrefix) pubSub)
    {
        pubSub = default;
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            if (!builder.TryGetValue("ProjectId", out var projectId) || string.IsNullOrWhiteSpace(projectId.ToString()))
            {
                return false;
            }

            pubSub = (projectId.ToString()!, builder.TryGetValue("ResourceNamePrefix", out var prefix) ? prefix.ToString() : null);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    static bool IsSqlServerConnectionString(string connectionString)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(new SqlConnectionStringBuilder(connectionString).InitialCatalog);
        }
        catch (ArgumentException)
        {
            // Not a key=value connection string, or contains keywords SqlClient doesn't know.
            return false;
        }
    }
}

/// <summary>The transport the load endpoint was configured with, for startup logging.</summary>
public sealed record SelectedTransport(string Name, bool SupportsDelayedDelivery);
