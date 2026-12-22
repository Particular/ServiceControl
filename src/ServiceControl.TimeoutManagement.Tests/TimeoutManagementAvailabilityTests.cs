namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NServiceBus;
using NServiceBus.CustomChecks;
using NServiceBus.Transport;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.InMemory;
using ServiceControl.Transports;

[TestFixture]
class TimeoutManagementAvailabilityTests
{
    const string CheckId = "TimeoutManagement.Availability";

    [Test]
    public async Task A_primary_keeps_running_and_reports_a_receiver_that_cannot_start()
    {
        var state = new TimeoutIngestionState();
        var lifetime = new RecordingLifetime();
        using var ingestion = CreateIngestion(state, isDedicated: false, lifetime);

        await ingestion.StartAsync(CancellationToken.None);
        Assert.That(() => state.LastFailure, Does.Contain("then restart ServiceControl").After(30_000, 50));
        await ingestion.StopAsync(CancellationToken.None);

        var result = await TimeoutManagementAvailabilityCustomCheck.ForReceiver(state, "primary.timeouts").PerformCheck();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lifetime.StopRequested, Is.False, "the component is optional in the primary");
            Assert.That(result.HasFailed, Is.True);
            Assert.That(result.FailureReason, Does.Contain("primary.timeouts").And.Contain("The queue is missing"));
            Assert.That(result.FailureReason, Does.Contain("The receiver is not retried").And.Not.Contain("retry automatically"), "a first start that fails is not retried");
        }
    }

    [Test]
    public async Task A_dedicated_host_stops_when_the_receiver_cannot_start()
    {
        var state = new TimeoutIngestionState();
        var lifetime = new RecordingLifetime();
        using var ingestion = CreateIngestion(state, isDedicated: true, lifetime);

        await ingestion.StartAsync(CancellationToken.None);
        await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await ingestion.StopAsync(CancellationToken.None);

        Assert.That(state.LastFailure, Is.EqualTo("The queue is missing"), "the stop does not add advice for a host that is not running");
    }

    [Test]
    public async Task The_receiver_check_passes_when_the_receiver_reports_no_failure()
    {
        var state = new TimeoutIngestionState();
        var check = TimeoutManagementAvailabilityCustomCheck.ForReceiver(state, "primary.timeouts");

        Assert.That((await check.PerformCheck()).HasFailed, Is.False);

        state.ReportError("transport down");
        Assert.That((await check.PerformCheck()).HasFailed, Is.True);

        state.Clear();
        Assert.That((await check.PerformCheck()).HasFailed, Is.False, "a receiver that recovers clears the failure");
    }

    [Test]
    public async Task The_inactive_component_check_names_the_reason_and_says_a_restart_is_needed()
    {
        var check = TimeoutManagementAvailabilityCustomCheck.ForInactiveComponent("the schema 'timeouts' cannot be read: login failed");

        var result = await check.PerformCheck();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Id, Is.EqualTo(CheckId));
            Assert.That(result.HasFailed, Is.True);
            Assert.That(result.FailureReason, Does.Contain("login failed").And.Contain("Restart ServiceControl"));
            Assert.That(result.FailureReason, Does.Not.Contain("--setup"), "the advice follows the reason, which is not always an unfinished setup");
        }
    }

    [Test]
    public async Task The_unavailable_check_is_a_failing_custom_check_of_a_host_without_the_component()
    {
        var services = new ServiceCollection();

        services.AddInactiveTimeoutManagementCheck("setup has not created the schema 'timeouts' and the queue 'primary.timeouts'. Run --setup");

        using var provider = services.BuildServiceProvider();
        var check = provider.GetServices<ICustomCheck>().Single();
        var result = await check.PerformCheck();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Id, Is.EqualTo(CheckId));
            Assert.That(result.HasFailed, Is.True);
            Assert.That(result.FailureReason, Does.Contain("Run --setup"));
        }
    }

    [Test]
    public void The_component_registers_the_same_check_id_for_its_receiver()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        builder.AddTimeoutManagement(new TimeoutManagementSettings { Queue = "primary.timeouts" }, new NoPersistence());

        using var provider = builder.Services.BuildServiceProvider();

        Assert.That(provider.GetServices<ICustomCheck>().Select(c => c.Id), Does.Contain(CheckId));
    }

    static TimeoutIngestion CreateIngestion(TimeoutIngestionState state, bool isDedicated, IHostApplicationLifetime lifetime)
    {
        var settings = new TimeoutManagementSettings { Queue = "primary.timeouts" };
        var store = new InMemoryTimeoutManagementStore();
        var processor = new TimeoutBatchProcessor(store, store, settings, new FakeTimeProvider(TestData.Now), NullLogger<TimeoutBatchProcessor>.Instance);

        return new TimeoutIngestion(settings, new FailingTransportCustomization(), new TransportSettings { EndpointName = "Particular.ServiceControl", ConnectionString = "c" },
            processor, state, new TimeoutIngestionHost(isDedicated), lifetime, NullLogger<TimeoutIngestion>.Instance);
    }

    sealed class FailingTransportCustomization : ITransportCustomization
    {
        public Task<TransportInfrastructure> CreateTransportInfrastructure(string name, TransportSettings transportSettings, OnMessage onMessage = null, OnError onError = null,
            Func<string, Exception, CancellationToken, Task> onCriticalError = null, TransportTransactionMode preferredTransactionMode = TransportTransactionMode.ReceiveOnly,
            int? maxConcurrency = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The queue is missing");

        public string ToTransportQualifiedQueueName(string queueName) => queueName;
        public void CustomizePrimaryEndpoint(EndpointConfiguration endpointConfiguration, TransportSettings transportSettings) => throw new NotImplementedException();
        public void AddTransportForPrimary(IServiceCollection services, TransportSettings transportSettings) => throw new NotImplementedException();
        public void CustomizeAuditEndpoint(EndpointConfiguration endpointConfiguration, TransportSettings transportSettings) => throw new NotImplementedException();
        public void AddTransportForAudit(IServiceCollection services, TransportSettings transportSettings) => throw new NotImplementedException();
        public void CustomizeMonitoringEndpoint(EndpointConfiguration endpointConfiguration, TransportSettings transportSettings) => throw new NotImplementedException();
        public void AddTransportForMonitoring(IServiceCollection services, TransportSettings transportSettings) => throw new NotImplementedException();
        public Task ProvisionQueues(TransportSettings transportSettings, IEnumerable<string> additionalQueues, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    sealed class RecordingLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool StopRequested => Stopped.Task.IsCompleted;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped.TrySetResult();
    }

    sealed class NoPersistence : ITimeoutManagementPersistence
    {
        public void AddPersistence(IServiceCollection services) => services.AddSingleton<IParkedMessageStore>(new InMemoryTimeoutManagementStore());

        public void AddInstaller(IServiceCollection services)
        {
        }

        public Task<bool> IsSetupComplete(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
