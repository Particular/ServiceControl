namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Commands;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.InMemory;
using ServiceControl.TimeoutManagement.Protocol;
using static ServiceControl.TimeoutManagement.Tests.TestData;

[TestFixture]
class TimeoutCommandServiceTests
{
    [TestCase(TimeoutOperationKind.Cancel)]
    [TestCase(TimeoutOperationKind.Reschedule)]
    [TestCase(TimeoutOperationKind.Trigger)]
    public async Task Dispatch_keeps_the_operator_version_when_the_timeout_advances_after_the_operation_starts(TimeoutOperationKind kind)
    {
        const string timeoutId = "t1";
        const long expectedVersion = 1;
        var store = new InMemoryTimeoutManagementStore();
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: timeoutId, version: expectedVersion)]);
        var dispatcher = new RecordingDispatcher();
        var commands = new TimeoutCommandService(new VersionAdvancingStore(store), new TimeoutIngestionState { Dispatcher = dispatcher },
            new TimeoutManagementSettings { Queue = "q" }, new FakeTimeProvider(Now), NullLogger<TimeoutCommandService>.Instance);

        var result = await (kind switch
        {
            TimeoutOperationKind.Cancel => commands.Cancel(timeoutId, expectedVersion),
            TimeoutOperationKind.Reschedule => commands.Reschedule(timeoutId, new RescheduleRequest(expectedVersion, Now.AddDays(1), null)),
            TimeoutOperationKind.Trigger => commands.Trigger(timeoutId, expectedVersion),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        });

        Assert.That(result.Outcome, Is.EqualTo(CommandOutcome.Accepted));
        var sent = dispatcher.Sent.Single();
        using var body = JsonDocument.Parse(sent.Body);
        Assert.Multiple(() =>
        {
            Assert.That(body.RootElement.GetProperty("expectedVersion").GetInt64(), Is.EqualTo(expectedVersion));
            // The endpoint finds the timeout by its current routing value, then rejects the command on the version.
            Assert.That(sent.Headers[SagaTimeoutsProtocol.Headers.Routing], Is.EqualTo("new-route"));
        });
    }

    sealed class VersionAdvancingStore(InMemoryTimeoutManagementStore store) : ITimeoutManagementStore
    {
        public async Task<StartOperationResult> StartOperation(StartOperationRequest request, CancellationToken cancellationToken = default)
        {
            var start = await store.StartOperation(request, cancellationToken);
            if (start.Outcome != StartOperationOutcome.Started)
            {
                return start;
            }

            await store.Ingest([Event(TimeoutEventType.Rescheduled, timeoutId: request.TimeoutId, version: request.ExpectedVersion + 1) with { Routing = "new-route" }], cancellationToken);
            var updated = await store.Get(request.TimeoutId, TimeSpan.Zero, request.NowUtc, cancellationToken);
            return start with { Timeout = updated, StoredVersion = updated.Summary.Version };
        }

        public Task<TimeoutDetails> Get(string timeoutId, TimeSpan overdueGracePeriod, DateTime nowUtc, CancellationToken cancellationToken = default) =>
            store.Get(timeoutId, overdueGracePeriod, nowUtc, cancellationToken);

        public Task<EndpointProtocolInfo> GetEndpointProtocol(string endpointName, CancellationToken cancellationToken = default) =>
            store.GetEndpointProtocol(endpointName, cancellationToken);

        public Task<IngestResult> Ingest(IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TimeoutPage> List(TimeoutListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimeoutHistoryEntry>> GetHistory(string timeoutId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<TimeoutGroup>> GetGroups(TimeoutGroupBy by, DateTime nowUtc, TimeSpan overdueGracePeriod, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TimeoutOperationInfo> GetOperation(string operationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RejectOperation(string operationId, string reason, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> Forget(string timeoutId, long expectedVersion, DateTime nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
