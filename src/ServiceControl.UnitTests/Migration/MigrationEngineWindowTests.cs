#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;

[TestFixture]
class MigrationEngineWindowTests
{
    static readonly DateTime StartedAt = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
    static readonly MigrationCategory Category = MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)!;

    static MigrationRow Row(string id) => new(id, new object(), new Dictionary<string, object?>());

    static (MigrationEngine Engine, InMemoryMigrationSource Source, InMemoryMigrationCheckpointStore Store) Build(DateTimeOffset now)
    {
        var source = new InMemoryMigrationSource();
        source.Seed(Category.Id, Row("a"));
        var store = new InMemoryMigrationCheckpointStore();
        var target = new InMemoryMigrationTarget(store);
        var options = new MigrationEngineOptions(5, 100);
        return (new MigrationEngine(source, target, store, new FakeTimeProvider(now), options, NullLogger<MigrationEngine>.Instance), source, store);
    }

    static MigrationCheckpoint CheckpointRow(MigrationCategoryState state, DateTime? startedAt, long? windowSeconds) =>
        new(Category.Id, state, null, 0, 0, null, null, startedAt, null, null, null) { StartedWindowSeconds = windowSeconds };

    [Test]
    public async Task A_rows_saved_window_reaches_the_reader_as_copiesFrom()
    {
        var (engine, source, store) = Build(new DateTimeOffset(StartedAt.AddDays(5)));
        await store.Upsert(CheckpointRow(MigrationCategoryState.NotStarted, StartedAt, (long)TimeSpan.FromDays(2).TotalSeconds));

        await engine.RunCategoryAsync(Category);

        Assert.That(source.NewestFirstReads.Single().CopiesFrom, Is.EqualTo(StartedAt - TimeSpan.FromDays(2)));
    }

    [Test]
    public async Task A_first_run_reads_its_window_from_the_moment_it_starts()
    {
        var now = new DateTimeOffset(StartedAt);
        var (engine, source, store) = Build(now);
        await store.Upsert(CheckpointRow(MigrationCategoryState.NotStarted, null, (long)TimeSpan.FromDays(2).TotalSeconds));

        await engine.RunCategoryAsync(Category);

        Assert.That(source.NewestFirstReads.Single().CopiesFrom, Is.EqualTo(now.UtcDateTime - TimeSpan.FromDays(2)));
    }

    [Test]
    public async Task A_restart_reads_the_same_window()
    {
        var (engine, source, store) = Build(new DateTimeOffset(StartedAt.AddDays(5)));
        await store.Upsert(CheckpointRow(MigrationCategoryState.InProgress, StartedAt, (long)TimeSpan.FromDays(2).TotalSeconds));

        await engine.RunCategoryAsync(Category);

        Assert.That(source.NewestFirstReads.Single().CopiesFrom, Is.EqualTo(StartedAt - TimeSpan.FromDays(2)), "StartedAt is saved once, so a restart reads the same range");
    }

    [Test]
    public async Task A_row_resumed_before_it_ever_ran_reads_its_window_from_the_moment_it_starts()
    {
        var now = new DateTimeOffset(StartedAt);
        var (engine, source, store) = Build(now);
        // ServicePulse resumes a paused category by saving it InProgress, which can happen before any run stamped StartedAt.
        await store.Upsert(CheckpointRow(MigrationCategoryState.InProgress, null, (long)TimeSpan.FromDays(2).TotalSeconds));

        await engine.RunCategoryAsync(Category);

        Assert.That(source.NewestFirstReads.Single().CopiesFrom, Is.EqualTo(now.UtcDateTime - TimeSpan.FromDays(2)));
    }

    [Test]
    public async Task A_row_with_no_saved_window_reads_with_no_window()
    {
        var (engine, source, store) = Build(new DateTimeOffset(StartedAt));
        await store.Upsert(CheckpointRow(MigrationCategoryState.NotStarted, null, null));

        await engine.RunCategoryAsync(Category);

        Assert.That(source.NewestFirstReads.Single().CopiesFrom, Is.Null);
    }
}
