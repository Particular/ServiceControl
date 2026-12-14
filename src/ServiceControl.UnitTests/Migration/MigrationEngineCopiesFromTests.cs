#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.Migration;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;

[TestFixture]
class MigrationEngineCopiesFromTests
{
    static readonly MigrationCategory EventLog = MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)!;
    static readonly MigrationCategory WithoutWindow = new(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryKind.Optional, CarriesBodies: false, Order: 1);
    static readonly DateTimeOffset StartedAt = new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567);
    static readonly DateTime CopiesFromAtStart = new(2026, 11, 5, 10, 0, 0, DateTimeKind.Utc);

    readonly InMemoryMigrationSource source = new();
    readonly InMemoryMigrationCheckpointStore store = new();
    InMemoryMigrationTarget target = null!;

    [SetUp]
    public void CreateTarget() => target = new InMemoryMigrationTarget(store) { DefaultBatchSize = 2 };

    static MigrationRow Row(string id) => new(id, new object(), new Dictionary<string, object?>());

    static DateTime At(int day, int hour = 0) => new(2026, 11, day, hour, 0, 0, DateTimeKind.Utc);

    static MigrationEngineOptions Options(int haltThresholdMinimum = 100) => new(5, haltThresholdMinimum);

    MigrationEngine Engine(MigrationEngineOptions? options = null, IMigrationSource? from = null, ILogger<MigrationEngine>? logger = null) =>
        new(from ?? source, target, store, new FakeTimeProvider(StartedAt), options ?? Options(), logger ?? NullLogger<MigrationEngine>.Instance);

    static MigrationCheckpoint InProgress(string categoryId, MigrationDateCursor? cursor, DateTime? copiesFrom, long copied = 0) =>
        new(categoryId, MigrationCategoryState.InProgress, cursor?.ToString(), copied, 0, null, null, At(18), At(18), null, null, Version: 0)
        {
            StartedWindowSeconds = MigrationCopiesFromRules.WindowFor(At(18), copiesFrom).WindowSeconds
        };

    async Task<MigrationCheckpoint> Seeded(MigrationCheckpoint checkpoint) => await store.Upsert(checkpoint);

    Task<MigrationCheckpoint> StartedEventLog() => Seeded(MigrationOperatorCommands.StartRow(EventLog.Id, StartedAt.UtcDateTime, CopiesFromAtStart));

    [Test]
    public async Task A_category_without_a_window_has_no_CopiesFrom_and_copies_every_row()
    {
        source.SeedDated(WithoutWindow.Id, (new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc), Row("old")));

        var settled = await Engine().RunCategoryAsync(WithoutWindow);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settled.CopiesFrom, Is.Null);
            Assert.That(target.WrittenRows(WithoutWindow.Id).Select(row => row.SourceId), Is.EqualTo(new[] { "old" }));
        }
    }

    [Test]
    public async Task A_required_category_never_gets_a_CopiesFrom()
    {
        var knownEndpoints = MigrationCategoryRegistry.Find(MigrationCategoryIds.KnownEndpoints)!;
        source.Seed(knownEndpoints.Id, Row("a"), Row("b"));

        var settled = await Engine().RunCategoryAsync(knownEndpoints);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settled.CopiesFrom, Is.Null);
            Assert.That(settled.SourceTotal, Is.Null, "the estimate is for the background copy's progress only");
            Assert.That(settled.Cursor, Is.EqualTo("b"), "a required category keeps the source's own cursor");
            Assert.That(source.EstimateCalls, Is.Empty);
            Assert.That(source.NewestFirstReads, Is.Empty);
        }
    }

    [Test]
    public async Task A_row_whose_cursor_is_older_than_CopiesFrom_settles_without_calling_the_source()
    {
        await Seeded(InProgress(EventLog.Id, new MigrationDateCursor(At(10), "passed"), copiesFrom: At(12), copied: 40) with { LastError = "The RavenDB migration source could not be opened" });

        var settled = await Engine(from: new SourceThatMustNotBeCalled()).RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settled.State, Is.EqualTo(MigrationCategoryState.Complete), "every row at or after the date is newer than the cursor, so the walk has passed them all");
            Assert.That(settled.LastError, Is.Null, "the outage that left the error no longer matters");
            Assert.That(settled.SettledAt, Is.EqualTo(StartedAt.UtcDateTime));
            Assert.That(settled.CopiedCount, Is.EqualTo(40));
        }
    }

    [Test]
    public async Task A_row_settled_without_the_source_settles_CompleteWithErrors_when_it_holds_fault_skips()
    {
        var faults = new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.RequiredValueMissing] = 2, [MigrationSkipReason.BlankGroupComment] = 5 };
        await Seeded(InProgress(EventLog.Id, new MigrationDateCursor(At(10), "passed"), copiesFrom: At(12)) with { SkippedCount = 7, SkipReasons = faults });

        var settled = await Engine(from: new SourceThatMustNotBeCalled()).RunCategoryAsync(EventLog);

        Assert.That(settled.State, Is.EqualTo(MigrationCategoryState.CompleteWithErrors), "the fault skips of earlier runs still mean rows were lost");
    }

    [Test]
    public async Task A_cursor_on_CopiesFrom_itself_still_reads_the_rest_of_that_instant()
    {
        var instant = At(12);
        source.SeedDated(EventLog.Id, (instant, Row("a")), (instant, Row("b")), (instant, Row("c")), (At(11), Row("older")));
        await Seeded(InProgress(EventLog.Id, new MigrationDateCursor(instant, "c"), copiesFrom: instant));

        var settled = await Engine().RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(target.RowsHandedToWrite(EventLog.Id).Select(row => row.SourceId), Is.EqualTo(new[] { "b", "a" }), "rows on the cursor's instant with a lower id are still in range");
            Assert.That(settled.State, Is.EqualTo(MigrationCategoryState.Complete));
        }
    }

    [Test]
    public async Task A_reopened_row_continues_from_its_cursor_without_rereading()
    {
        source.SeedDated(EventLog.Id, (At(18), Row("copied 1")), (At(14), Row("copied 2")), (At(10), Row("newly in range")), (At(6), Row("older still")));
        var complete = await Seeded(InProgress(EventLog.Id, new MigrationDateCursor(At(14), "copied 2"), copiesFrom: At(12), copied: 2) with { State = MigrationCategoryState.Complete, SettledAt = At(19) });

        await store.Upsert(MigrationOperatorCommands.MoveCopiesFromRow(complete, At(8), StartedAt.UtcDateTime));
        var settled = await Engine().RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(target.RowsHandedToWrite(EventLog.Id).Select(row => row.SourceId), Is.EqualTo(new[] { "newly in range" }), "nothing at or before the cursor is read again");
            Assert.That(settled.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(settled.CopiedCount, Is.EqualTo(3), "counts are totals across every run");
            Assert.That(settled.StartedAt, Is.EqualTo(At(18)), "StartedAt records the first start only");
        }
    }

    [Test]
    public async Task A_batch_cursor_that_is_not_a_date_cursor_leaves_the_category_copying_with_the_error()
    {
        var settled = await Engine(from: new ScriptedNewestFirstSource(new MigrationBatch([Row("a")], "EventLogItems/a"))).RunCategoryAsync(EventLog);

        AssertStillCopyingWith(settled, "not a date cursor");
    }

    [Test]
    public async Task A_document_id_cursor_left_on_an_optional_row_leaves_the_category_copying_with_the_error()
    {
        source.Seed(EventLog.Id, Row("a"));
        await Seeded(InProgress(EventLog.Id, null, CopiesFromAtStart) with { Cursor = "EventLogItems/40" });

        var settled = await Engine().RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            AssertStillCopyingWith(settled, "EventLogItems/40");
            Assert.That(target.RowsHandedToWrite(EventLog.Id), Is.Empty, "a walk cannot resume from a document id, so it must not start again from the newest row");
        }
    }

    [Test]
    public async Task A_batch_cursor_older_than_CopiesFrom_leaves_the_category_copying_with_the_error()
    {
        var pastTheDate = new MigrationDateCursor(CopiesFromAtStart.AddSeconds(-1), "a").ToString();
        await StartedEventLog();

        var settled = await Engine(from: new ScriptedNewestFirstSource(new MigrationBatch([Row("a")], pastTheDate))).RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            AssertStillCopyingWith(settled, "before its copies-from date");
            Assert.That(target.RowsHandedToWrite(EventLog.Id), Is.Empty, "a row out of range is never written");
        }
    }

    [Test]
    public async Task A_batch_cursor_newer_than_the_one_before_leaves_the_category_copying_with_the_error()
    {
        var first = new MigrationBatch([Row("a")], new MigrationDateCursor(At(14), "a").ToString());
        var newer = new MigrationBatch([Row("b")], new MigrationDateCursor(At(15), "b").ToString());

        var settled = await Engine(from: new ScriptedNewestFirstSource(first, newer)).RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            AssertStillCopyingWith(settled, "not walking newest first");
            Assert.That(MigrationDateCursor.Parse(settled.Cursor!).SourceId, Is.EqualTo("a"), "the batch before the bad one committed");
        }
    }

    [Test]
    public async Task The_halt_threshold_counts_only_the_reopened_run()
    {
        var rows = Enumerable.Range(0, 40).Select(position => (At(10).AddMinutes(-position), Row($"new {position:D2}"))).ToArray();
        source.SeedDated(EventLog.Id, rows);
        foreach (var (_, row) in rows.Take(20))
        {
            target.RejectKey(row.SourceId, MigrationSkipReason.RequiredValueMissing);
        }

        var complete = await Seeded(InProgress(EventLog.Id, new MigrationDateCursor(At(14), "copied"), copiesFrom: At(12), copied: 100_000) with { State = MigrationCategoryState.Complete, SettledAt = At(19) });
        await store.Upsert(MigrationOperatorCommands.MoveCopiesFromRow(complete, At(1), StartedAt.UtcDateTime));
        target.DefaultBatchSize = 40;

        var settled = await Engine(Options(haltThresholdMinimum: 10)).RunCategoryAsync(EventLog);

        Assert.That(settled.State, Is.EqualTo(MigrationCategoryState.Halted), "20 of the 40 rows of this run, not 20 of over 100,000, decide the halt");
    }

    [Test]
    public async Task A_first_run_writes_the_estimate_of_the_rows_from_CopiesFrom()
    {
        source.SeedDated(EventLog.Id, (At(18), Row("a")), (At(10), Row("b")), (At(1), Row("too old")));
        await StartedEventLog();
        Upserts upserts = new(store);

        await new MigrationEngine(source, target, upserts, new FakeTimeProvider(StartedAt), Options(), NullLogger<MigrationEngine>.Instance).RunCategoryAsync(EventLog);
        var firstInProgress = upserts.Saved.First(saved => saved.State == MigrationCategoryState.InProgress);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.EstimateCalls, Is.EqualTo(new[] { (EventLog.Id, (DateTime?)CopiesFromAtStart) }), "the estimate counts the range the start date bounds");
            Assert.That(firstInProgress.SourceTotal, Is.EqualTo(2), "the estimate goes in the write that sets the row copying");
            Assert.That(firstInProgress.CopiesFrom, Is.EqualTo(CopiesFromAtStart));
        }
    }

    [Test]
    public async Task A_first_run_of_an_optional_category_without_a_window_writes_the_estimate_of_every_row()
    {
        source.Seed(WithoutWindow.Id, Row("a"), Row("b"), Row("c"));
        await Seeded(MigrationOperatorCommands.StartRow(WithoutWindow.Id, StartedAt.UtcDateTime, copiesFrom: null));
        Upserts upserts = new(store);

        await new MigrationEngine(source, target, upserts, new FakeTimeProvider(StartedAt), Options(), NullLogger<MigrationEngine>.Instance).RunCategoryAsync(WithoutWindow);
        var firstInProgress = upserts.Saved.First(saved => saved.State == MigrationCategoryState.InProgress);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.EstimateCalls, Is.EqualTo(new[] { (WithoutWindow.Id, (DateTime?)null) }));
            Assert.That(firstInProgress.SourceTotal, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task A_resumed_row_keeps_its_estimate_without_counting_again()
    {
        source.Seed(EventLog.Id, Row("a"), Row("b"));
        await Seeded(InProgress(EventLog.Id, null, CopiesFromAtStart) with { SourceTotal = 9000 });

        var settled = await Engine().RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.EstimateCalls, Is.Empty, "pause, resume and restarts must not recount");
            Assert.That(settled.SourceTotal, Is.EqualTo(9000));
        }
    }

    [Test]
    public async Task A_run_after_a_date_change_estimates_the_source_total_again()
    {
        source.SeedDated(EventLog.Id, (At(18), Row("a")), (At(14), Row("b")), (At(10), Row("c")), (At(6), Row("d")));
        var row = await Seeded(InProgress(EventLog.Id, new MigrationDateCursor(At(18), "a"), copiesFrom: At(12), copied: 1) with { SourceTotal = 2 });

        var moved = await store.Upsert(MigrationOperatorCommands.MoveCopiesFromRow(row, At(8), StartedAt.UtcDateTime));
        var settled = await Engine().RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved.SourceTotal, Is.Null, "the total depends on the date, so the change clears it on a row that reads again");
            Assert.That(source.EstimateCalls, Is.EqualTo(new[] { (EventLog.Id, (DateTime?)At(8)) }));
            Assert.That(settled.SourceTotal, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task An_estimate_that_throws_leaves_the_total_empty_and_the_copy_carries_on()
    {
        source.Seed(EventLog.Id, Row("a"), Row("b"));
        source.EstimateFailure = new TimeoutException("The index count timed out");
        var logger = new CapturingLogger();

        var settled = await Engine(logger: logger).RunCategoryAsync(EventLog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settled.State, Is.EqualTo(MigrationCategoryState.Complete), "the estimate only feeds a percentage");
            Assert.That(settled.SourceTotal, Is.Null);
            Assert.That(logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message), Has.Some.Contain(EventLog.Id));
        }
    }

    [Test]
    public void An_estimate_cancelled_by_the_callers_token_is_a_shutdown()
    {
        source.Seed(EventLog.Id, Row("a"));
        using var stopping = new CancellationTokenSource();
        source.StopOnEstimate = stopping;

        Assert.ThrowsAsync<OperationCanceledException>(() => Engine().RunCategoryAsync(EventLog, stopping.Token));
    }

    static void AssertStillCopyingWith(MigrationCheckpoint settled, string error)
    {
        Assert.That(settled.State, Is.EqualTo(MigrationCategoryState.InProgress), "an optional category stays copying and the next start retries it");
        Assert.That(settled.LastError, Does.Contain(error));
    }

    sealed class Upserts(IMigrationCheckpointStore inner) : IMigrationCheckpointStore
    {
        public List<MigrationCheckpoint> Saved { get; } = [];

        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => inner.ReadAll(cancellationToken);

        public Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default) => inner.Read(categoryId, cancellationToken);

        public async Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            var saved = await inner.Upsert(checkpoint, cancellationToken);
            Saved.Add(saved);
            return saved;
        }
    }

    sealed class ScriptedNewestFirstSource(params MigrationBatch[] batches) : IMigrationSource
    {
        public async IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationCategory category, MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var batch in batches)
            {
                await Task.Yield();
                yield return batch;
            }
        }

        public Task<long?> EstimateCount(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);

        public Task Open(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyList<IMigrationStartupCheck> ContributedChecks(MigrationCategoryKind copying) => [];

        public IReadOnlyList<MigrationSettingValue> Configuration => [];

        public Task<string> Version(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<MigrationBatch> Read(MigrationCategory category, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) => throw new NotSupportedException("An optional category is read newest first.");

        public Task<MigrationBody?> ReadBody(MigrationCategory category, string sourceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IReadOnlyCollection<string> SupportedCategoryIds => [.. MigrationCategoryRegistry.All.Select(category => category.Id)];

        public IReadOnlyDictionary<string, Type> DocumentTypes => MigrationCategoryRegistry.All.ToDictionary(category => category.Id, _ => typeof(object));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class SourceThatMustNotBeCalled : IMigrationSource
    {
        const string Refusal = "A row whose walk passed its date settles without the source, so it settles during a source outage too.";

        public Task Open(CancellationToken cancellationToken = default) => throw new InvalidOperationException(Refusal);

        public IReadOnlyList<IMigrationStartupCheck> ContributedChecks(MigrationCategoryKind copying) => throw new InvalidOperationException(Refusal);

        public IReadOnlyList<MigrationSettingValue> Configuration => throw new InvalidOperationException(Refusal);

        public Task<string> Version(CancellationToken cancellationToken = default) => throw new InvalidOperationException(Refusal);

        public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Refusal);

        public IAsyncEnumerable<MigrationBatch> Read(MigrationCategory category, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Refusal);

        public IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationCategory category, MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Refusal);

        public Task<long?> EstimateCount(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Refusal);

        public Task<MigrationBody?> ReadBody(MigrationCategory category, string sourceId, CancellationToken cancellationToken = default) => throw new InvalidOperationException(Refusal);

        public IReadOnlyCollection<string> SupportedCategoryIds => throw new InvalidOperationException(Refusal);

        public IReadOnlyDictionary<string, Type> DocumentTypes => throw new InvalidOperationException(Refusal);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
