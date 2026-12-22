namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore;
using static ServiceControl.TimeoutManagement.Tests.TestData;

/// <summary>
/// Forces the interleavings of two writers that apply overlapping batches. One writer is held still after each statement of its script while
/// the other writer applies its whole batch, so every statement boundary is covered. Whatever the interleaving, the final state is the one
/// of the rule: the highest (version, rank) wins and the details of every event are merged.
/// </summary>
abstract class InterleavingTests
{
    protected abstract Task<StoreHarness> CreateHarness();

    // The cancel of version 3 and the request and reschedules that carry the details, split over two batches the way two ingestion writers split them.
    static TimeoutEvent[] Details(string id) =>
    [
        Event(TimeoutEventType.Requested, timeoutId: id, sent: Now),
        Event(TimeoutEventType.Rescheduled, timeoutId: id, version: 2, due: Now.AddHours(2), sent: Now.AddMinutes(1)),
        Event(TimeoutEventType.Rescheduled, timeoutId: id, version: 3, due: Now.AddHours(3), sent: Now.AddMinutes(2))
    ];

    static TimeoutEvent[] Cancel(string id) => [Event(TimeoutEventType.Canceled, timeoutId: id, version: 3, sent: Now.AddMinutes(3))];

    static async Task<string[]> StepNames(StoreHarness harness)
    {
        var steps = new List<string> { "stage" };
        var store = harness.Provider.GetRequiredService<EfTimeoutManagementStore>();
        store.AfterIngestStep = step => { steps.Add(step); return Task.CompletedTask; };
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "probe")]);
        store.AfterIngestStep = null;
        return [.. steps.Distinct()];
    }

    [Test]
    public async Task Every_interleaving_of_a_cancel_batch_and_a_details_batch_ends_in_the_same_state()
    {
        await using var probe = await CreateHarness();
        var steps = await StepNames(probe);
        var failures = new List<string>();

        foreach (var pauseAfter in steps)
        {
            foreach (var heldWriterIsCancel in new[] { true, false })
            {
                await using var harness = await CreateHarness();
                var id = "race";
                var held = heldWriterIsCancel ? Cancel(id) : Details(id);
                var other = heldWriterIsCancel ? Details(id) : Cancel(id);

                var store = harness.Provider.GetRequiredService<EfTimeoutManagementStore>();
                var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var fired = 0;

                store.AfterIngestStep = async step =>
                {
                    if (step == pauseAfter && Interlocked.Exchange(ref fired, 1) == 0)
                    {
                        paused.SetResult();
                        await release.Task;
                    }
                };

                var heldTask = Task.Run(() => store.Ingest(held));
                await paused.Task.WaitAsync(TimeSpan.FromSeconds(30));

                // The other writer runs while the held one sits inside its transaction. It may have to wait for the locks of the held writer, and then it
                // finishes when the held one does.
                var otherTask = Task.Run(() => store.Ingest(other));
                await Task.WhenAny(otherTask, Task.Delay(TimeSpan.FromSeconds(2)));

                release.SetResult();
                await Task.WhenAll(heldTask, otherTask).WaitAsync(TimeSpan.FromSeconds(60));
                store.AfterIngestStep = null;

                var details = await harness.Store.Get(id, TimeSpan.Zero, Now);
                var problems = new List<string>();

                if (details is null)
                {
                    problems.Add("the timeout is missing");
                }
                else
                {
                    if (details.Summary.State != TimeoutState.Canceled || details.Summary.Version != 3)
                    {
                        problems.Add($"state {details.Summary.State} v{details.Summary.Version}, expected Canceled v3");
                    }

                    if (details.Summary.DueUtc != Now.AddHours(3) || details.Payload is null || details.Summary.RequestedUtc != Now || details.CorrelationValue != "order-1")
                    {
                        problems.Add($"details due={details.Summary.DueUtc:o} payload={(details.Payload is null ? "none" : "set")} requested={details.Summary.RequestedUtc:o} correlation={details.CorrelationValue ?? "none"}");
                    }
                }

                if (problems.Count > 0)
                {
                    failures.Add($"held writer {(heldWriterIsCancel ? "cancel" : "details")} paused after '{pauseAfter}': {string.Join("; ", problems)}");
                }
            }
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
    }

    [TestCase(TimeoutEventType.Requested, false)]
    [TestCase(TimeoutEventType.Rescheduled, false)]
    [TestCase(TimeoutEventType.Requested, true)]
    [TestCase(TimeoutEventType.Rescheduled, true)]
    public async Task Saga_completion_serializes_with_timeout_requests_and_reschedules(TimeoutEventType eventType, bool completionFirst)
    {
        await using var harness = await CreateHarness();
        var store = harness.Provider.GetRequiredService<EfTimeoutManagementStore>();
        // The timeout and saga keys map to SQL Server stripes 4224 and 1091, so a collision cannot serialize the writers.
        const string id = "saga-race";
        var details = Event(eventType, timeoutId: id, endpoint: "Sales", sagaId: "saga-1", version: eventType == TimeoutEventType.Requested ? 1 : 2);
        var completion = Event(TimeoutEventType.SagaCompleted, endpoint: details.EndpointName, sagaId: details.SagaId, sent: Now.AddMinutes(1));
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Hold the first writer after its tombstone check but before it writes any timeout or tombstone.
        store.AfterIngestStep = step => step == "mark-late" && paused.TrySetResult() ? release.Task : Task.CompletedTask;

        var heldTask = store.Ingest([completionFirst ? completion : details]);
        Task otherTask = Task.CompletedTask;
        var stepTimeout = TimeSpan.FromSeconds(30);
        try
        {
            await paused.Task.WaitAsync(stepTimeout);

            var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.AfterIngestStep = step =>
            {
                if (step == "stage")
                {
                    staged.TrySetResult();
                }
                return Task.CompletedTask;
            };

            otherTask = store.Ingest([completionFirst ? details : completion]);
            await staged.Task.WaitAsync(stepTimeout);
            await Task.WhenAny(otherTask, Task.Delay(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(heldTask, otherTask).WaitAsync(TimeSpan.FromSeconds(60));
            store.AfterIngestStep = null;
        }

        var timeout = await store.Get(id, TimeSpan.Zero, Now);
        if (completionFirst)
        {
            Assert.That(timeout, Is.Null, "the tombstone must prevent a new timeout row");
        }
        else
        {
            Assert.That(timeout?.Summary.State, Is.EqualTo(TimeoutState.SagaCompleted));
        }
    }

    [Test]
    public async Task A_batch_that_was_applied_and_delivered_again_after_a_crash_changes_nothing()
    {
        await using var harness = await CreateHarness();
        var batch = Details("redelivered").Concat(Cancel("redelivered")).ToArray();

        await harness.Store.Ingest(batch);
        var before = await harness.Store.Get("redelivered", TimeSpan.Zero, Now);

        // The batch committed but its messages were not acknowledged, so the transport delivers them again, with newer events behind them.
        var again = await harness.Store.Ingest([.. batch, Event(TimeoutEventType.Requested, timeoutId: "next")]);
        var after = await harness.Store.Get("redelivered", TimeSpan.Zero, Now);

        Assert.Multiple(async () =>
        {
            Assert.That(after.Summary, Is.EqualTo(before.Summary));
            Assert.That(after.Payload.Bytes, Is.EqualTo(before.Payload.Bytes));
            Assert.That(after.CorrelationValue, Is.EqualTo("order-1"));
            Assert.That(again.HistoryAppended, Is.EqualTo(1), "only the new event adds history");
            Assert.That((await harness.Store.GetHistory("redelivered")).Count, Is.EqualTo(4));
        });
    }
}
