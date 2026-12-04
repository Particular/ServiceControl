#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;

[TestFixture]
class MigrationEngineCopyTests
{
    static MigrationRow Row(string id) => new(id, new { Name = id }, new Dictionary<string, object?>());

    [Test]
    public async Task Copies_every_row_and_finishes_Complete_when_nothing_was_skipped()
    {
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"), Row("c"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var target = new InMemoryMigrationTarget(checkpointStore) { DefaultBatchSize = 2 };
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(checkpoint.CopiedCount, Is.EqualTo(3));
            Assert.That(checkpoint.SkippedCount, Is.Zero);
            Assert.That(checkpoint.Cursor, Is.EqualTo("c"));
            Assert.That(checkpoint.StartedAt, Is.Not.Null);
            Assert.That(checkpoint.SettledAt, Is.Not.Null);
            Assert.That(target.WrittenRows(category.Id), Has.Count.EqualTo(3));
        }
    }

    [Test]
    public async Task A_first_run_leaves_the_source_total_null_and_every_batch_moves_LastProgressAt()
    {
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"), Row("c"), Row("d"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var target = new InMemoryMigrationTarget(checkpointStore) { DefaultBatchSize = 2 };
        var startedAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var betweenBatches = TimeSpan.FromMinutes(1);
        var clock = new FakeTimeProvider(startedAt);
        var stamps = new List<DateTime?>();
        // The engine stamps the checkpoint before the target sees it, so moving the clock in here is what
        // makes a stamp that never moves show up as two identical entries.
        target.BeforeWrite = extending =>
        {
            stamps.Add(extending.LastProgressAt);
            clock.Advance(betweenBatches);
        };
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, clock, options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint.SourceTotal, Is.Null, "counting the source is a full pass over it, which on a big category could trip the stall watchdog before a row is copied");
            Assert.That(stamps, Is.EqualTo(new DateTime?[] { startedAt.UtcDateTime, (startedAt + betweenBatches).UtcDateTime }), "the stall watchdog stops a copy whose LastProgressAt stops moving, so every batch has to move it");
            Assert.That(checkpoint.LastProgressAt, Is.EqualTo((startedAt + betweenBatches).UtcDateTime), "the saved row carries the last batch's stamp");
        }
    }

    [Test]
    public async Task A_category_that_read_fewer_rows_than_the_source_holds_still_settles_complete()
    {
        // The row says the source held 10 and the source yields 2. The engine judges only its own accounting,
        // so a read that ends early is not something it can see, and only the verify step shows it.
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("d"), Row("e"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        await checkpointStore.Upsert(new MigrationCheckpoint(category.Id, MigrationCategoryState.InProgress, null, 0, 0, 10, null, DateTime.UtcNow, DateTime.UtcNow, null, null));
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(checkpoint.CopiedCount, Is.EqualTo(2));
            Assert.That(checkpoint.SettledAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task An_optional_category_whose_outcomes_do_not_add_up_to_the_rows_read_settles_halted()
    {
        var category = MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)!;
        var checkpoint = await RunWithOneRowUnaccountedFor(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(category.Kind, Is.EqualTo(MigrationCategoryKind.Optional));
            Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.Halted));
            Assert.That(checkpoint.LastError, Does.Contain("read 4 rows").And.Contain("accounted for 3"));
            Assert.That(checkpoint.LastError, Does.Not.Contain("--retry=").And.Not.Contain("--abandon="));
        }
    }

    [Test]
    public async Task A_required_category_whose_outcomes_do_not_add_up_to_the_rows_read_settles_halted()
    {
        var category = MigrationCategoryRegistry.Find(MigrationCategoryIds.KnownEndpoints)!;
        var checkpoint = await RunWithOneRowUnaccountedFor(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(category.Kind, Is.EqualTo(MigrationCategoryKind.Required));
            Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.Halted));
            Assert.That(checkpoint.LastError, Does.Contain("read 4 rows").And.Contain("accounted for 3"));
            Assert.That(checkpoint.LastError, Does.Not.Contain("--retry=").And.Not.Contain("--abandon="));
        }
    }

    // The target commits a checkpoint and a result that agree with each other, so only the rows read can show the one it lost.
    static Task<MigrationCheckpoint> RunWithOneRowUnaccountedFor(MigrationCategory category)
    {
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"), Row("c"), Row("d"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var target = new InMemoryMigrationTarget(checkpointStore) { DefaultBatchSize = 4, UnderReportBy = 1 };
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        return engine.RunCategoryAsync(category);
    }

    [Test]
    public async Task A_category_with_no_rows_finishes_Complete_without_a_cursor()
    {
        // The ordinary state of several required categories on a small instance: nothing to copy is a
        // finished category, not a category that never ran.
        var category = MigrationCategoryRegistry.Find("MessageRedirects")!;
        var source = new InMemoryMigrationSource();
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That((checkpoint.CopiedCount, checkpoint.SkippedCount), Is.EqualTo((0L, 0L)));
            Assert.That(checkpoint.Cursor, Is.Null);
            Assert.That(checkpoint.SettledAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task The_moment_a_category_settles_comes_from_the_injected_clock()
    {
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var target = new InMemoryMigrationTarget(checkpointStore);
        var settledAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var clock = new FakeTimeProvider(settledAt);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, clock, options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        Assert.That(checkpoint.SettledAt, Is.EqualTo(settledAt.UtcDateTime), "a wall-clock read here would drift from every other time the migration reports");
    }

    [Test]
    public async Task A_category_already_CompleteWithErrors_is_left_alone_on_a_second_run()
    {
        // Failed waits for the operator, so a start returns the row as it is rather than reading the category again.
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var finishedWithSkips = new MigrationCheckpoint(category.Id, MigrationCategoryState.CompleteWithErrors, "b", 1, 1, 2,
            new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.BodyUnreadable] = 1 }, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, null);
        await checkpointStore.Upsert(finishedWithSkips);
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint, Is.EqualTo(finishedWithSkips with { Version = 1 }), "the row is read back untouched, at the version the seeding save left it");
            Assert.That(target.WrittenRows(category.Id), Is.Empty);
        }
    }

    [Test]
    public async Task A_category_already_Halted_is_left_alone_on_a_second_run()
    {
        // Failed waits for the operator, so a start returns the row as it is rather than reading the category again.
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var halted = new MigrationCheckpoint(category.Id, MigrationCategoryState.Halted, "a", 1, 0, null, null, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, "Halted: the target was unreachable");
        await checkpointStore.Upsert(halted);
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint, Is.EqualTo(halted with { Version = 1 }), "the row is read back untouched, at the version the seeding save left it");
            Assert.That(target.WrittenRows(category.Id), Is.Empty);
        }
    }

    [Test]
    public async Task A_category_already_Complete_is_left_alone_on_a_second_run()
    {
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var alreadyDone = new MigrationCheckpoint(category.Id, MigrationCategoryState.Complete, "a", 1, 0, 1, null, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, null);
        await checkpointStore.Upsert(alreadyDone);
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint, Is.EqualTo(alreadyDone with { Version = 1 }), "the row is read back untouched, at the version the seeding save left it");
            Assert.That(target.WrittenRows(category.Id), Is.Empty);
        }
    }

    [Test]
    public async Task A_paused_category_is_left_alone()
    {
        var category = MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var paused = new MigrationCheckpoint(category.Id, MigrationCategoryState.Paused, "a", 1, 0, null, null, DateTime.UtcNow, DateTime.UtcNow, null, null);
        await checkpointStore.Upsert(paused);
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint, Is.EqualTo(paused with { Version = 1 }), "the row is read back untouched, at the version the seeding save left it");
            Assert.That(target.WrittenRows(category.Id), Is.Empty);
        }
    }

    [Test]
    public async Task The_merged_and_changed_rows_the_target_reports_add_up_for_each_category_in_this_run()
    {
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"), Row("c"), Row("d"), Row("e"), Row("f"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var engine = new MigrationEngine(source, new MergingTarget(checkpointStore), checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);

        await engine.RunCategoryAsync(category);

        Assert.That(engine.MergedAndChangedThisRun, Is.EquivalentTo(new Dictionary<string, (long Merged, long Changed)> { [category.Id] = (2, 4) }),
            "the checkpoint does not hold these counts, so the summary after the copy has only what the engine adds up");
    }

    [Test]
    public async Task A_category_that_finishes_below_its_counted_total_logs_a_warning_with_both_numbers()
    {
        var logger = await CopyThreeRowsCountedAs(5);

        var warning = logger.Entries.Single(entry => entry.Level == LogLevel.Warning);
        Assert.That(warning.Message, Does.Contain("KnownEndpoints").And.Contain("3 of the 5 rows").And.Contain("2 rows are missing").And.Contain("source removed during the copy").And.Contain("reader fault"));
    }

    [Test]
    public async Task A_category_that_accounts_for_its_whole_counted_total_logs_no_warning()
    {
        var logger = await CopyThreeRowsCountedAs(3);

        Assert.That(logger.Entries.Where(entry => entry.Level >= LogLevel.Warning), Is.Empty);
    }

    [Test]
    public async Task A_category_that_was_not_counted_logs_no_warning()
    {
        var logger = await CopyThreeRowsCountedAs(null);

        Assert.That(logger.Entries.Where(entry => entry.Level >= LogLevel.Warning), Is.Empty);
    }

    [Test]
    public async Task A_category_that_ends_with_a_fault_skip_below_its_counted_total_logs_no_gap_warning()
    {
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"), Row("c"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        await checkpointStore.Upsert(new MigrationCheckpoint(category.Id, MigrationCategoryState.NotStarted, null, 0, 0, 10, null, null, null, null, null));
        var target = new InMemoryMigrationTarget(checkpointStore);
        target.RejectKey("a", MigrationSkipReason.RequiredValueMissing);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var logger = new CapturingLogger();

        var checkpoint = await new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, logger).RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.CompleteWithErrors));
            Assert.That(logger.Entries.Where(entry => entry.Level >= LogLevel.Warning), Is.Empty);
        }
    }

    static async Task<CapturingLogger> CopyThreeRowsCountedAs(long? sourceTotal)
    {
        var category = MigrationCategoryRegistry.Find("KnownEndpoints")!;
        var source = new InMemoryMigrationSource();
        source.Seed(category.Id, Row("a"), Row("b"), Row("c"));
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        await checkpointStore.Upsert(new MigrationCheckpoint(category.Id, MigrationCategoryState.NotStarted, null, 0, 0, sourceTotal, null, null, null, null, null));
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.Zero, 5, 100);
        var logger = new CapturingLogger();

        var checkpoint = await new MigrationEngine(source, target, checkpointStore, new FakeTimeProvider(), options, logger).RunCategoryAsync(category);

        Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.Complete));
        return logger;
    }

    // Reports one row of every batch merged and two of the rest changed.
    internal sealed class MergingTarget(IMigrationCheckpointStore checkpointStore) : IMigrationTarget
    {
        public Task Open(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<int> BatchSizeFor(MigrationCategory category, CancellationToken cancellationToken = default) => Task.FromResult(3);

        public async Task<MigrationWriteResult> Write(MigrationCategory category, MigrationBatch batch, MigrationCheckpoint checkpointToExtend, CancellationToken cancellationToken = default)
        {
            var saved = await checkpointStore.Upsert(checkpointToExtend.Extend(batch.Rows.Count - 1, 0, 1, null), cancellationToken);
            return new MigrationWriteResult(saved, batch.Rows.Count - 1, 0, [], AlreadyPresent: 1, Merged: 1, Changed: 2);
        }

        public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default) => Task.FromResult(0L);

        public Task<MigrationCheckpoint> ResetForRetry(MigrationCheckpoint reset, CancellationToken cancellationToken = default) => checkpointStore.Upsert(reset, cancellationToken);

        public IReadOnlyCollection<string> SupportedCategoryIds => [.. MigrationCategoryRegistry.All.Select(category => category.Id)];

        public IReadOnlyDictionary<string, Type> DocumentTypes => MigrationCategoryRegistry.All.ToDictionary(category => category.Id, _ => typeof(object));
    }
}
