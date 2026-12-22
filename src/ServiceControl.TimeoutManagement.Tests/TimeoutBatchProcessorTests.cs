namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NServiceBus.Transport;
using NUnit.Framework;
using ServiceControl.Infrastructure.Ingestion;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.InMemory;
using ServiceControl.TimeoutManagement.Protocol;

[TestFixture]
class TimeoutBatchProcessorTests
{
    InMemoryTimeoutManagementStore store;
    RecordingDispatcher dispatcher;
    TimeoutBatchProcessor processor;

    [SetUp]
    public void SetUp()
    {
        store = new InMemoryTimeoutManagementStore();
        dispatcher = new RecordingDispatcher();
        var settings = new TimeoutManagementSettings { Queue = "Particular.ServiceControl.timeouts" };
        processor = new TimeoutBatchProcessor(store, store, settings, new FakeTimeProvider(TestData.Now), NullLogger<TimeoutBatchProcessor>.Instance);
    }

    [Test]
    public async Task Understood_parked_and_invalid_messages_are_each_acknowledged_and_handled()
    {
        var requested = TestData.Context(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), TestData.RequestedBody());
        var parked = TestData.Context(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested, "saga-timeouts/2.0"), TestData.RequestedBody("t2"));
        var invalid = TestData.Context(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), "garbage");
        var batch = new List<MessageContext> { requested, parked, invalid };

        await processor.Process(batch, dispatcher, "error");

        Assert.Multiple(async () =>
        {
            Assert.That(batch.All(c => c.GetTaskCompletionSource().Task.IsCompletedSuccessfully), Is.True);
            Assert.That(await store.Get("t1", TimeSpan.Zero, TestData.Now), Is.Not.Null);
            Assert.That(await store.Get("t2", TimeSpan.Zero, TestData.Now), Is.Null, "parked events are not applied");
            Assert.That((await store.GetSummary()).Count, Is.EqualTo(1));
            Assert.That(dispatcher.Sent, Has.Count.EqualTo(1));
            Assert.That(dispatcher.Sent[0].Destination, Is.EqualTo("error"));
            Assert.That(dispatcher.Sent[0].Headers["NServiceBus.FailedQ"], Is.EqualTo("Particular.ServiceControl.timeouts"));
            Assert.That(dispatcher.Sent[0].Headers, Does.ContainKey("NServiceBus.ExceptionInfo.Message"));
        });
    }

    [Test]
    public async Task A_failed_write_leaves_the_messages_unacknowledged_for_the_transport_to_redeliver()
    {
        var failing = new ThrowingStore();
        var failingProcessor = new TimeoutBatchProcessor(failing, store, new TimeoutManagementSettings { Queue = "q" }, new FakeTimeProvider(TestData.Now), NullLogger<TimeoutBatchProcessor>.Instance);
        var context = TestData.Context(TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested), TestData.RequestedBody());

        Assert.ThrowsAsync<InvalidOperationException>(() => failingProcessor.Process([context], dispatcher, "error"));
        Assert.That(context.GetTaskCompletionSource().Task.IsCompleted, Is.False);
    }

    [Test]
    public async Task Duplicate_events_in_a_batch_leave_one_timeout_and_one_history_entry()
    {
        var headers = TestData.Headers(SagaTimeoutsProtocol.WireNames.TimeoutRequested);
        var batch = new List<MessageContext> { TestData.Context(headers, TestData.RequestedBody()), TestData.Context(headers, TestData.RequestedBody()) };

        await processor.Process(batch, dispatcher, "error");

        Assert.That((await store.GetHistory("t1"))!.Count, Is.EqualTo(1));
    }

    sealed class ThrowingStore : ITimeoutManagementStore
    {
        public Task<IngestResult> Ingest(IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default) => throw new InvalidOperationException("database is down");
        public Task<TimeoutPage> List(TimeoutListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TimeoutDetails> Get(string timeoutId, TimeSpan overdueGracePeriod, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimeoutHistoryEntry>> GetHistory(string timeoutId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimeoutGroup>> GetGroups(TimeoutGroupBy by, DateTime nowUtc, TimeSpan overdueGracePeriod, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StartOperationResult> StartOperation(StartOperationRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TimeoutOperationInfo> GetOperation(string operationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RejectOperation(string operationId, string reason, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> Forget(string timeoutId, long expectedVersion, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<EndpointProtocolInfo> GetEndpointProtocol(string endpointName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

sealed class RecordingDispatcher : IMessageDispatcher
{
    public List<(string Destination, Dictionary<string, string> Headers, byte[] Body)> Sent { get; } = [];

    public Task Dispatch(TransportOperations outgoingMessages, TransportTransaction transaction, CancellationToken cancellationToken = default)
    {
        foreach (var operation in outgoingMessages.UnicastTransportOperations)
        {
            Sent.Add((operation.Destination, new Dictionary<string, string>(operation.Message.Headers), operation.Message.Body.ToArray()));
        }

        return Task.CompletedTask;
    }
}
