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
using ServiceControl.TimeoutManagement.Commands;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence.InMemory;
using ServiceControl.Transports;

[TestFixture]
class TimeoutIngestionStartTests
{
    [Test]
    public async Task A_start_cancelled_while_the_receiver_starts_tears_down_and_keeps_commands_unavailable()
    {
        var transport = new FakeTransport { BlockFirstStartReceive = true };
        var fixture = CreateFixture(transport);
        using var cancellation = new CancellationTokenSource();

        var start = fixture.Ingestion.EnsureStarted(cancellation.Token);
        await transport.StartReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(fixture.State.Dispatcher, Is.Null, "commands wait until the receiver runs");

        await cancellation.CancelAsync();
        Assert.ThrowsAsync<TaskCanceledException>(async () => await start, "the original cancellation reaches the caller");
        var result = await fixture.Commands.Cancel("t1", 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transport.Infrastructures, Has.Count.EqualTo(1));
            Assert.That(transport.Infrastructures[0].ShutdownCalls, Is.EqualTo(1), "the infrastructure is shut down");
            Assert.That(transport.Infrastructures[0].ShutdownWasCancelled, Is.False, "the expired startup token must not cancel cleanup");
            Assert.That(transport.Infrastructures[0].Receiver.StopReceiveCalls, Is.EqualTo(1), "the receiver is stopped");
            Assert.That(fixture.State.Dispatcher, Is.Null);
            Assert.That(result.Outcome, Is.EqualTo(CommandOutcome.NotAvailable));
        }

        await fixture.Ingestion.EnsureStarted(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transport.Infrastructures, Has.Count.EqualTo(2), "the next attempt creates the infrastructure again instead of finding a receiver");
            Assert.That(fixture.State.Dispatcher, Is.SameAs(transport.Infrastructures[1].Dispatcher));
        }
    }

    [Test]
    public async Task A_failure_after_the_receiver_ran_says_that_the_attempts_continue()
    {
        var transport = new FakeTransport();
        var fixture = CreateFixture(transport);

        await fixture.Ingestion.EnsureStarted(CancellationToken.None);
        await transport.OnCriticalError("the broker closed the connection", new InvalidOperationException("closed"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.State.LastFailure, Does.StartWith("the broker closed the connection."));
            Assert.That(fixture.State.LastFailure, Does.Contain("retry automatically").And.Contain("queue exists").And.Contain("transport is reachable").And.Contain("logs"));
            Assert.That(fixture.State.LastFailure, Does.Not.Contain("not retried").And.Not.Contain("restart ServiceControl"));
            Assert.That(fixture.State.Dispatcher, Is.Null, "the failed receiver is torn down");
        }
    }

    static Fixture CreateFixture(FakeTransport transport)
    {
        var settings = new TimeoutManagementSettings { Queue = "primary.timeouts" };
        var store = new InMemoryTimeoutManagementStore();
        var processor = new TimeoutBatchProcessor(store, store, settings, new FakeTimeProvider(TestData.Now), NullLogger<TimeoutBatchProcessor>.Instance);
        var state = new TimeoutIngestionState();
        var ingestion = new TimeoutIngestion(settings, transport, new TransportSettings { EndpointName = "Particular.ServiceControl", ConnectionString = "c" },
            processor, state, new TimeoutIngestionHost(IsDedicated: false), new StubLifetime(), NullLogger<TimeoutIngestion>.Instance);
        var commands = new TimeoutCommandService(store, state, settings, new FakeTimeProvider(TestData.Now), NullLogger<TimeoutCommandService>.Instance);

        return new Fixture(ingestion, state, commands);
    }

    sealed record Fixture(TimeoutIngestion Ingestion, TimeoutIngestionState State, TimeoutCommandService Commands);

    sealed class FakeTransport : ITransportCustomization
    {
        public bool BlockFirstStartReceive { get; init; }
        public TaskCompletionSource StartReceiveEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<FakeInfrastructure> Infrastructures { get; } = [];
        public Func<string, Exception, CancellationToken, Task> OnCriticalError { get; private set; }

        public Task<TransportInfrastructure> CreateTransportInfrastructure(string name, TransportSettings transportSettings, OnMessage onMessage = null, OnError onError = null,
            Func<string, Exception, CancellationToken, Task> onCriticalError = null, TransportTransactionMode preferredTransactionMode = TransportTransactionMode.ReceiveOnly,
            int? maxConcurrency = null, CancellationToken cancellationToken = default)
        {
            OnCriticalError = onCriticalError;
            var blockStartReceive = BlockFirstStartReceive && Infrastructures.Count == 0;
            var infrastructure = new FakeInfrastructure(name, blockStartReceive ? StartReceiveEntered : null);
            Infrastructures.Add(infrastructure);
            return Task.FromResult<TransportInfrastructure>(infrastructure);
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

    sealed class FakeInfrastructure : TransportInfrastructure
    {
        public FakeInfrastructure(string queue, TaskCompletionSource startReceiveEntered)
        {
            Receiver = new FakeReceiver(queue, startReceiveEntered);
            Dispatcher = new RecordingDispatcher();
            Receivers = new Dictionary<string, IMessageReceiver> { [queue] = Receiver };
        }

        public FakeReceiver Receiver { get; }
        public int ShutdownCalls { get; private set; }
        public bool ShutdownWasCancelled { get; private set; }

        public override Task Shutdown(CancellationToken cancellationToken = default)
        {
            ShutdownWasCancelled = cancellationToken.IsCancellationRequested;
            ShutdownCalls++;
            return Task.CompletedTask;
        }

        public override string ToTransportAddress(QueueAddress address) => address.BaseAddress;
    }

    sealed class FakeReceiver(string id, TaskCompletionSource startReceiveEntered) : IMessageReceiver
    {
        public string Id { get; } = id;
        public ISubscriptionManager Subscriptions => null;
        public string ReceiveAddress => Id;

        public Task Initialize(PushRuntimeSettings limitations, OnMessage onMessage, OnError onError, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int StopReceiveCalls { get; private set; }

        public async Task StartReceive(CancellationToken cancellationToken = default)
        {
            if (startReceiveEntered is null)
            {
                return;
            }

            startReceiveEntered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public Task ChangeConcurrency(PushRuntimeSettings limitations, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopReceive(CancellationToken cancellationToken = default)
        {
            StopReceiveCalls++;
            return Task.CompletedTask;
        }
    }

    sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
