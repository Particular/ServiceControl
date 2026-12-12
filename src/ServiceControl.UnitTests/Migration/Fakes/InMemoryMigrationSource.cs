#nullable enable
namespace ServiceControl.UnitTests.Migration.Fakes;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Persistence.DataMigration;

public sealed class InMemoryMigrationSource : IMigrationSource
{
    /// <summary>
    /// The walk date of the first row <see cref="Seed" /> seeds. Later rows are dated one second apart counting back from
    /// it, so the first seeded row is the newest and a newest-first walk keeps the seeding order. It is later than every
    /// clock the tests use, so the copies-from date a window gives never leaves a seeded row out.
    /// </summary>
    public static readonly DateTime NewestSeededAt = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    readonly Dictionary<string, List<(DateTime At, MigrationRow Row)>> rowsByCategory = [];
    readonly Dictionary<string, (int Times, Exception Failure)> bodyFailures = [];
    readonly Dictionary<string, Exception[]> bodyFailuresInTurn = [];
    readonly Dictionary<string, int> bodyReadAttempts = [];
    readonly Dictionary<string, MigrationBody?> bodies = [];
    // The loader reads several bodies at once, so the attempt counts and the in-flight count are shared between threads.
    readonly Lock bodyReadGate = new();
    TaskCompletionSource? heldBodyReads;
    int bodyReadsInFlight;

    public IReadOnlyList<MigrationSettingValue> Configuration { get; set; } = [];

    public string Version { get; set; } = "in-memory";

    public void Seed(string categoryId, params MigrationRow[] rows) =>
        rowsByCategory[categoryId] = [.. rows.Select((row, position) => (NewestSeededAt.AddSeconds(-position), row))];

    /// <summary>
    /// Seeds rows with the walk dates given, in UTC. Read still hands them back in the order given.
    /// </summary>
    public void SeedDated(string categoryId, params (DateTime At, MigrationRow Row)[] rows) => rowsByCategory[categoryId] = [.. rows];

    /// <summary>
    /// Makes <see cref="EstimateCount" /> throw this instead of counting.
    /// </summary>
    public Exception? EstimateFailure { get; set; }

    /// <summary>
    /// Makes <see cref="EstimateCount" /> behave like a host shutting down: the token is cancelled and the count throws.
    /// </summary>
    public CancellationTokenSource? StopOnEstimate { get; set; }

    /// <summary>
    /// The copies-from date of every <see cref="EstimateCount" /> call, in order.
    /// </summary>
    public List<(string CategoryId, DateTime? CopiesFrom)> EstimateCalls { get; } = [];

    /// <summary>
    /// The resume cursor and copies-from date of every <see cref="ReadNewestFirst" /> call, in order.
    /// </summary>
    public List<(string CategoryId, MigrationDateCursor? ResumeAfter, DateTime? CopiesFrom)> NewestFirstReads { get; } = [];

    public void SetBody(string sourceId, MigrationBody? body) => bodies[sourceId] = body;

    public void FailBodyReads(string sourceId, int times, Exception failure) => bodyFailures[sourceId] = (times, failure);

    /// <summary>
    /// Fails the body reads for this row with one exception per attempt, in order, so a test can tell one attempt's error from another's. An attempt past the end of the list reads the body normally.
    /// </summary>
    public void FailBodyReadsInTurn(string sourceId, params Exception[] failuresInAttemptOrder) => bodyFailuresInTurn[sourceId] = failuresInAttemptOrder;

    /// <summary>
    /// Makes the body read for this row behave like a host shutting down: the token is cancelled and the read throws.
    /// </summary>
    public (string SourceId, CancellationTokenSource Source)? StopOnBodyRead { get; set; }

    public int BodyReadAttempts(string sourceId)
    {
        lock (bodyReadGate)
        {
            return bodyReadAttempts.GetValueOrDefault(sourceId);
        }
    }

    /// <summary>
    /// The most body reads that were open at the same moment since the source was created.
    /// </summary>
    public int PeakBodyReadsInFlight { get; private set; }

    /// <summary>
    /// Makes every body read wait until <see cref="ReleaseBodyReads" /> is called. A waiting read already counts as an attempt and as open.
    /// </summary>
    public void HoldBodyReads() => heldBodyReads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Lets every held body read carry on, and every later one run without waiting. Call <see cref="HoldBodyReads" /> first.
    /// </summary>
    public void ReleaseBodyReads() => heldBodyReads!.SetResult();

    /// <summary>
    /// Completes once at least this many body reads are open at the same moment.
    /// </summary>
    public async Task BodyReadsInFlight(int count, CancellationToken cancellationToken = default)
    {
        while (Volatile.Read(ref bodyReadsInFlight) < count)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
        }
    }

    /// <summary>
    /// What Open throws, or null to open normally.
    /// </summary>
    public Exception? OpenFailure { get; set; }

    /// <summary>
    /// Whether Open was called, even when it threw.
    /// </summary>
    public bool Opened { get; private set; }

    public Task Open(CancellationToken cancellationToken = default)
    {
        Opened = true;
        return OpenFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    /// <summary>
    /// The checks this source contributes to every copy.
    /// </summary>
    public IReadOnlyList<IMigrationStartupCheck> Checks { get; set; } = [];

    public IReadOnlyList<IMigrationStartupCheck> ContributedChecks(MigrationCategoryKind copying) => Checks;

    Task<string> IMigrationSource.Version(CancellationToken cancellationToken) => Task.FromResult(Version);

    /// <summary>
    /// The categories this source claims it cannot read. They are left out of <see cref="SupportedCategoryIds" />.
    /// </summary>
    public HashSet<string> Unsupported { get; } = [];

    /// <summary>
    /// Every category Count was called for, in call order, once per call.
    /// </summary>
    public List<string> CountedCategories { get; } = [];

    public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default)
    {
        CountedCategories.Add(category.Id);

        return Task.FromResult<long>(rowsByCategory.TryGetValue(category.Id, out var rows) ? rows.Count : 0);
    }

    public async Task<long?> EstimateCount(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        EstimateCalls.Add((category.Id, copiesFrom));

        if (StopOnEstimate is { } stop)
        {
            await stop.CancelAsync();
            throw new OperationCanceledException(stop.Token);
        }

        if (EstimateFailure is { } failure)
        {
            throw failure;
        }

        var rows = rowsByCategory.GetValueOrDefault(category.Id) ?? [];

        return rows.Count(entry => copiesFrom is null || entry.At >= copiesFrom);
    }

    public async IAsyncEnumerable<MigrationBatch> Read(
        MigrationCategory category,
        string? resumeAfter,
        int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var rows = (rowsByCategory.GetValueOrDefault(category.Id) ?? []).Select(entry => entry.Row).ToList();
        var startIndex = 0;

        if (resumeAfter is not null)
        {
            var cursorIndex = rows.FindIndex(r => r.SourceId == resumeAfter);
            if (cursorIndex < 0)
            {
                throw new InvalidOperationException($"Category {category.Id} was asked to resume after {resumeAfter}, a cursor this source never issued");
            }
            startIndex = cursorIndex + 1;
        }

        for (var i = startIndex; i < rows.Count; i += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = rows.Skip(i).Take(batchSize).ToArray();
            yield return new MigrationBatch(slice, slice[^1].SourceId);
            await Task.Yield();
        }
    }

    public async IAsyncEnumerable<MigrationBatch> ReadNewestFirst(
        MigrationCategory category,
        MigrationDateCursor? resumeAfter,
        DateTime? copiesFrom,
        int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        NewestFirstReads.Add((category.Id, resumeAfter, copiesFrom));

        var walk = (rowsByCategory.GetValueOrDefault(category.Id) ?? [])
            .OrderByDescending(entry => entry.At)
            .ThenByDescending(entry => entry.Row.SourceId, StringComparer.Ordinal)
            .Where(entry => copiesFrom is null || entry.At >= copiesFrom)
            .Where(entry => resumeAfter is not { } cursor || entry.At < cursor.At || (entry.At == cursor.At && string.CompareOrdinal(entry.Row.SourceId, cursor.SourceId) < 0))
            .ToList();

        for (var i = 0; i < walk.Count; i += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = walk.Skip(i).Take(batchSize).ToArray();
            yield return new MigrationBatch([.. slice.Select(entry => entry.Row)], new MigrationDateCursor(slice[^1].At, slice[^1].Row.SourceId).ToString());
            await Task.Yield();
        }
    }

    public async Task<MigrationBody?> ReadBody(MigrationCategory category, string sourceId, CancellationToken cancellationToken = default)
    {
        await Task.Yield();

        int attempt;

        lock (bodyReadGate)
        {
            attempt = bodyReadAttempts[sourceId] = bodyReadAttempts.GetValueOrDefault(sourceId) + 1;
            PeakBodyReadsInFlight = Math.Max(PeakBodyReadsInFlight, Interlocked.Increment(ref bodyReadsInFlight));
        }

        try
        {
            if (heldBodyReads is { } held)
            {
                await held.Task;
            }

            if (StopOnBodyRead is { } stop && stop.SourceId == sourceId)
            {
                await stop.Source.CancelAsync();
                throw new OperationCanceledException(stop.Source.Token);
            }

            if (bodyFailures.TryGetValue(sourceId, out var failures) && attempt <= failures.Times)
            {
                throw failures.Failure;
            }

            if (bodyFailuresInTurn.TryGetValue(sourceId, out var failuresInTurn) && attempt <= failuresInTurn.Length)
            {
                throw failuresInTurn[attempt - 1];
            }

            return bodies.GetValueOrDefault(sourceId);
        }
        finally
        {
            Interlocked.Decrement(ref bodyReadsInFlight);
        }
    }

    // Every registered category outside Unsupported, not just the seeded ones: Seed writes rowsByCategory after construction,
    // and the interface promises an answer that does not change across Open.
    public IReadOnlyCollection<string> SupportedCategoryIds => [.. MigrationCategoryRegistry.All.Select(category => category.Id).Where(id => !Unsupported.Contains(id))];

    public IReadOnlyDictionary<string, Type> DocumentTypes => MigrationCategoryRegistry.All.ToDictionary(category => category.Id, _ => typeof(object));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
