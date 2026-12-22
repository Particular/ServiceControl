namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NServiceBus;
using NServiceBus.Transport;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence.InMemory;
using ServiceControl.Transports;

[TestFixture]
class TimeoutIngestionTransportTests
{
    [Test]
    public async Task The_receiver_uses_the_primary_transport_settings_with_a_concurrency_of_its_own()
    {
        var primarySettings = new TransportSettings { EndpointName = "Particular.ServiceControl", ConnectionString = "c", MaxConcurrency = 10 };
        primarySettings.Set("Transport.Topology", "chosen by the primary");
        var transport = new RecordingTransportCustomization();
        var settings = new TimeoutManagementSettings { Queue = "Particular.ServiceControl.timeouts", IngestionMaxConcurrency = 64 };
        var store = new InMemoryTimeoutManagementStore();
        var processor = new TimeoutBatchProcessor(store, store, settings, new FakeTimeProvider(TestData.Now), NullLogger<TimeoutBatchProcessor>.Instance);

        using var ingestion = new TimeoutIngestion(settings, transport, primarySettings, processor, new TimeoutIngestionState(), new TimeoutIngestionHost(IsDedicated: true), new StubLifetime(), NullLogger<TimeoutIngestion>.Instance);
        await ingestion.StartAsync(CancellationToken.None);
        var call = await transport.Created.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await ingestion.StopAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Name, Is.EqualTo("Particular.ServiceControl.timeouts"));
            Assert.That(call.Settings, Is.SameAs(primarySettings), "transport-specific entries, such as the Azure Service Bus topology, stay with the settings");
            Assert.That(call.MaxConcurrency, Is.EqualTo(64));
            Assert.That(primarySettings.MaxConcurrency, Is.EqualTo(10), "the primary's settings are not changed");
        }
    }

    sealed record Call(string Name, TransportSettings Settings, int? MaxConcurrency);

    sealed class RecordingTransportCustomization : ITransportCustomization
    {
        public TaskCompletionSource<Call> Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TransportInfrastructure> CreateTransportInfrastructure(string name, TransportSettings transportSettings, OnMessage onMessage = null, OnError onError = null,
            Func<string, Exception, CancellationToken, Task> onCriticalError = null, TransportTransactionMode preferredTransactionMode = TransportTransactionMode.ReceiveOnly,
            int? maxConcurrency = null, CancellationToken cancellationToken = default)
        {
            Created.TrySetResult(new Call(name, transportSettings, maxConcurrency));
            throw new InvalidOperationException("The test only records the call.");
        }

        public string ToTransportQualifiedQueueName(string queueName) => queueName;
        public void CustomizePrimaryEndpoint(EndpointConfiguration endpointConfiguration, TransportSettings transportSettings) => throw new NotImplementedException();
        public void AddTransportForPrimary(IServiceCollection services, TransportSettings transportSettings) => throw new NotImplementedException();
        public void CustomizeAuditEndpoint(EndpointConfiguration endpointConfiguration, TransportSettings transportSettings) => throw new NotImplementedException();
        public void AddTransportForAudit(IServiceCollection services, TransportSettings transportSettings) => throw new NotImplementedException();
        public void CustomizeMonitoringEndpoint(EndpointConfiguration endpointConfiguration, TransportSettings transportSettings) => throw new NotImplementedException();
        public void AddTransportForMonitoring(IServiceCollection services, TransportSettings transportSettings) => throw new NotImplementedException();
        public Task ProvisionQueues(TransportSettings transportSettings, IEnumerable<string> additionalQueues, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
