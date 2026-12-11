namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore;
using static ServiceControl.TimeoutManagement.Tests.TestData;

/// <summary>
/// Measures the storage on its own, without the transport: how many events per second the batch writers apply for a batch size and a number of
/// parallel writers. Run it on purpose: <c>dotnet test --filter Category=Benchmark</c> with the connection strings of a database, and read the output.
/// The events follow the load generator of the end-to-end run: a request for every timeout, reschedules, cancels and triggers, duplicates, all of
/// it shuffled, so the events of one timeout land in different batches.
/// </summary>
[TestFixture]
[Category("Benchmark")]
[Explicit("Measures throughput, takes minutes and needs a database")]
[NonParallelizable]
abstract class IngestionBenchmark
{
    protected abstract Task<StoreHarness> CreateHarness();

    static List<TimeoutEvent> Generate(int timeouts, int seed)
    {
        var random = new Random(seed);
        var events = new List<TimeoutEvent>();
        for (var i = 0; i < timeouts; i++)
        {
            var id = Guid.NewGuid().ToString("N");
            var saga = $"saga-{i % 400}";
            var last = random.Next(1, 4);
            events.Add(Event(TimeoutEventType.Requested, timeoutId: id, sagaId: saga, host: $"host-{i % 3}", endpoint: $"Endpoint{i % 5}"));
            for (var v = 2; v <= last; v++)
            {
                events.Add(Event(TimeoutEventType.Rescheduled, timeoutId: id, version: v, sagaId: saga, host: $"host-{i % 3}", endpoint: $"Endpoint{i % 5}", sent: Now.AddSeconds(v)));
            }

            var end = random.Next(5);
            if (end < 2)
            {
                events.Add(Event(end == 0 ? TimeoutEventType.Canceled : TimeoutEventType.Triggered, timeoutId: id, version: last, sagaId: saga, host: $"host-{i % 3}", endpoint: $"Endpoint{i % 5}", sent: Now.AddMinutes(1)));
            }
        }

        events.AddRange(events.Take(events.Count / 10).ToList());
        return [.. events.OrderBy(_ => random.Next())];
    }

    [Test]
    public async Task Steps()
    {
        await using var harness = await CreateHarness();
        var store = harness.Provider.GetRequiredService<EfTimeoutManagementStore>();
        var times = new ConcurrentDictionary<string, List<double>>();
        var watch = new Stopwatch();
        store.AfterIngestStep = step =>
        {
            times.GetOrAdd(step, _ => []).Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            return Task.CompletedTask;
        };

        var events = Generate(1500, 3);
        await store.Ingest(events.Take(5).ToArray());
        foreach (var times1 in times.Values)
        {
            times1.Clear();
        }

        watch.Restart();
        foreach (var batch in events.Skip(5).Chunk(int.Parse(Environment.GetEnvironmentVariable("TM_BENCH_BATCH") ?? "5")).Take(100))
        {
            watch.Restart();
            await store.Ingest(batch);
        }

        foreach (var (step, list) in times.OrderByDescending(t => t.Value.Sum()))
        {
            TestContext.Out.WriteLine($"STEP {step,-20} avg_ms={list.Average():0.0} total_ms={list.Sum():0}");
        }
    }

    [TestCase(5, 1)]
    [TestCase(32, 1)]
    [TestCase(32, 2)]
    [TestCase(32, 4)]
    [TestCase(64, 1)]
    [TestCase(64, 2)]
    [TestCase(64, 4)]
    [TestCase(128, 1)]
    [TestCase(128, 2)]
    [TestCase(128, 4)]
    [TestCase(256, 1)]
    [TestCase(256, 2)]
    [TestCase(256, 4)]
    [TestCase(512, 4)]
    public async Task Measure(int batchSize, int writers)
    {
        await using var harness = await CreateHarness();
        var store = harness.Provider.GetRequiredService<EfTimeoutManagementStore>();
        var events = Generate(int.Parse(Environment.GetEnvironmentVariable("TM_BENCH_TIMEOUTS") ?? "4000"), 7);
        var batches = new ConcurrentQueue<TimeoutEvent[]>(events.Chunk(batchSize));
        var batchCount = batches.Count;

        // One warm-up batch so the first connection and the model are not in the number.
        await store.Ingest([Event(TimeoutEventType.Requested, timeoutId: "warmup")]);

        var latencies = new ConcurrentBag<double>();
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
        {
            while (batches.TryDequeue(out var batch))
            {
                var batchClock = Stopwatch.StartNew();
                await store.Ingest(batch);
                latencies.Add(batchClock.Elapsed.TotalMilliseconds);
            }
        })));
        clock.Stop();

        var sorted = latencies.Order().ToArray();
        TestContext.Out.WriteLine(
            $"RESULT batch={batchSize} writers={writers} events={events.Count} batches={batchCount} seconds={clock.Elapsed.TotalSeconds:0.00} " +
            $"events_per_s={events.Count / clock.Elapsed.TotalSeconds:0} batch_ms_median={sorted[sorted.Length / 2]:0} batch_ms_p95={sorted[(int)(sorted.Length * 0.95)]:0} retries={store.IngestRetries}");
    }
}

[TestFixture]
class SqlServerIngestionBenchmark : IngestionBenchmark
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.SqlServer();
}

[TestFixture]
class PostgreSqlIngestionBenchmark : IngestionBenchmark
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.PostgreSql();
}
