namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.Infrastructure.DomainEvents;
using ServiceControl.Migration;
using ServiceControl.Migration.Checks;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;
using ServiceControl.UnitTests.Operations;

// The engine throttles between optional batches on the clock the run resolves, and a fake clock nobody advances would hold the second batch for ever.
[TestFixture]
[NonParallelizable]
class OptionalCategoryCopierTests
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [SetUp]
    public void TurnOffTheThrottle() => Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_THROTTLEPAUSEMILLISECONDS", "0");

    [TearDown]
    public void ClearEnvironmentVariables() => Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_THROTTLEPAUSEMILLISECONDS", null);

    [Test]
    public async Task A_persister_without_checkpoints_needs_no_source_or_target()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        var logger = new ErrorLogger();

        await RunToTheEnd(services, new InMemoryMigrationSourceFactory(new InMemoryMigrationSource()), coordinator, logger);

        Assert.That(logger.Errors, Is.Empty, "an idle copier must not attempt to resolve or open a source or target");
    }

    [Test]
    public async Task A_database_that_never_migrated_needs_no_source_or_target()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IMigrationCheckpointStore>(new InMemoryMigrationCheckpointStore())
            .BuildServiceProvider();
        using var coordinator = new MigrationCopierCoordinator(new FakeTimeProvider());
        var logger = new ErrorLogger();

        await RunToTheEnd(services, new InMemoryMigrationSourceFactory(new InMemoryMigrationSource()), coordinator, logger);

        Assert.That(logger.Errors, Is.Empty, "an idle copier must not attempt to resolve or open a source or target");
    }

    [TestCase(MigrationCategoryState.Complete)]
    [TestCase(MigrationCategoryState.Abandoned)]
    public async Task Finished_optional_categories_end_the_copier_without_creating_a_source(MigrationCategoryState state)
    {
        var fixture = new Fixture();
        await fixture.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        var checkpoint = await fixture.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, state));
        using var services = fixture.Services();
        var logger = new ErrorLogger();

        await RunToTheEnd(services, fixture.SourceFactory, fixture.Coordinator, logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Errors, Is.Empty);
            Assert.That(fixture.SourceFactory.Created, Is.Zero);
            Assert.That(await fixture.Store.Read(checkpoint.CategoryId), Is.EqualTo(checkpoint));
        }
    }

    [Test]
    public async Task A_failed_optional_category_leaves_the_copier_waiting_without_a_run()
    {
        var fixture = new Fixture();
        await fixture.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        var checkpoint = await fixture.Store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted));
        using var services = fixture.Services();
        var logger = new ErrorLogger();
        using var copier = new OptionalCategoryCopier(services, fixture.SourceFactory, new StartedLifetime(), fixture.Coordinator, logger);

        await copier.StartAsync(CancellationToken.None);
        await WaitUntil(() => fixture.SourceFactory.Created == 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(copier.ExecuteTask.IsCompleted, Is.False, "the loop waits for a retry or an abandon from ServicePulse");
            Assert.That(fixture.Coordinator.Snapshot.StartedAt, Is.Null, "a Failed category is the operator's, so no run began");
            Assert.That(await fixture.Store.Read(checkpoint.CategoryId), Is.EqualTo(checkpoint));
        }

        await copier.StopAsync(CancellationToken.None);
        await copier.ExecuteTask.WaitAsync(Patience);

        Assert.That(logger.Errors, Is.Empty);
    }

    [Test]
    public async Task A_stop_and_wake_during_a_run_are_not_lost()
    {
        var fixture = new Fixture();
        await fixture.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        var ids = await fixture.SeedEventLog(4);
        fixture.Target.DefaultBatchSize = 2;
        fixture.Target.BeforeWrite = checkpoint =>
        {
            if (MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) && cursor.SourceId == ids[1])
            {
                _ = fixture.Coordinator.StopRun(TimeSpan.Zero);
                fixture.Coordinator.SignalResume();
            }
        };
        using var services = fixture.Services();
        var logger = new ErrorLogger();

        await RunToTheEnd(services, fixture.SourceFactory, fixture.Coordinator, logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Errors, Is.Empty);
            Assert.That((await fixture.Store.Read(MigrationCategoryIds.EventLog)).State, Is.EqualTo(MigrationCategoryState.Complete), "the loop ran again after the stop instead of waiting for a wake it had already been given");
            Assert.That(fixture.Target.RowsHandedToWrite(MigrationCategoryIds.EventLog).Select(row => row.SourceId), Is.Unique.And.EquivalentTo(ids));
            Assert.That(fixture.SourceFactory.Created, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task A_cancel_while_a_write_hangs_is_carried_out_by_the_loop_once_the_hang_ends()
    {
        var fixture = new Fixture();
        var ids = await fixture.SeedEventLog(6);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Target.DefaultBatchSize = 2;
        fixture.Target.HangOnCall = 2;
        fixture.Target.BeforeWrite = checkpoint =>
        {
            if (MigrationDateCursor.TryParse(checkpoint.Cursor, out var cursor) && cursor.SourceId == ids[3])
            {
                writing.TrySetResult();
            }
        };
        using var services = fixture.Services();
        var logger = new ErrorLogger();
        using var copier = new OptionalCategoryCopier(services, fixture.SourceFactory, new StartedLifetime(), fixture.Coordinator, logger);

        await copier.StartAsync(CancellationToken.None);
        await writing.Task.WaitAsync(Patience);

        Assert.That(fixture.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Running));

        fixture.Cancel();
        await copier.ExecuteTask.WaitAsync(Patience);
        await copier.StopAsync(CancellationToken.None);

        var row = await fixture.Store.Read(MigrationCategoryIds.EventLog);
        var notStarted = MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional && category.Id != MigrationCategoryIds.EventLog).Select(category => category.Id);
        var cancelled = fixture.DomainEvents.RaisedEvents.OfType<MigrationCancelled>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Errors, Is.Empty);
            Assert.That(row.State, Is.EqualTo(MigrationCategoryState.Abandoned));
            Assert.That(MigrationDateCursor.Parse(row.Cursor!).SourceId, Is.EqualTo(ids[1]), "the hanging write never committed, so the row is abandoned at the last committed batch");
            Assert.That(row.CopiedCount, Is.EqualTo(2));
            Assert.That((await fixture.Store.ReadAll()).Where(checkpoint => notStarted.Contains(checkpoint.CategoryId)).Select(checkpoint => checkpoint.State),
                Is.EqualTo(Enumerable.Repeat(MigrationCategoryState.Abandoned, 3)), "a cancel also gives up the categories nobody started, or the copy would never finish");
            Assert.That(fixture.Readiness.CancelRequestedMarker, Is.Null);
            Assert.That(fixture.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Idle));
            Assert.That(cancelled.AbandonedCategoryIds, Is.EquivalentTo(notStarted.Append(MigrationCategoryIds.EventLog)));
            Assert.That(cancelled.CopiedCount, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task A_copier_stopped_by_an_error_runs_again_on_resume()
    {
        var fixture = new Fixture();
        await fixture.AbandonOptionalCategoriesExcept(MigrationCategoryIds.EventLog);
        await fixture.SeedEventLog(2);
        fixture.Target.FailOnCallNumber = 1;
        using var services = fixture.Services();
        var logger = new ErrorLogger();
        using var copier = new OptionalCategoryCopier(services, fixture.SourceFactory, new StartedLifetime(), fixture.Coordinator, logger);

        await copier.StartAsync(CancellationToken.None);
        await WaitUntil(() => fixture.Coordinator.Snapshot.RunState == MigrationCopierRunState.Stopped);

        Assert.That(copier.ExecuteTask.IsCompleted, Is.False, "an operator can resume after an error without restarting ServiceControl");

        fixture.Target.FailOnCallNumber = null;
        copier.Wake();
        await copier.ExecuteTask.WaitAsync(Patience);
        await copier.StopAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await fixture.Store.Read(MigrationCategoryIds.EventLog)).State, Is.EqualTo(MigrationCategoryState.Complete));
            Assert.That(fixture.Coordinator.Snapshot.RunState, Is.EqualTo(MigrationCopierRunState.Idle));
            Assert.That(fixture.Coordinator.Snapshot.LastError, Is.Null, "the error that stopped the earlier run is not this run's");
        }
    }

    [Test]
    public async Task A_failed_run_is_logged_and_the_next_wake_still_runs_one()
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(Checkpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted));
        using var services = new ServiceCollection()
            .AddSingleton<IMigrationCheckpointStore>(store)
            .AddSingleton<IMigrationTargetReadiness>(new InMemoryMigrationTargetReadiness(TimeProvider.System))
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        var runs = new RunCountingServices(services);
        var logger = new ErrorLogger();
        using var coordinator = new MigrationCopierCoordinator(TimeProvider.System);
        using var copier = new OptionalCategoryCopier(runs, new InMemoryMigrationSourceFactory(new InMemoryMigrationSource()), new StartedLifetime(), coordinator, logger);
        await copier.StartAsync(CancellationToken.None);
        await runs.NextRun();

        copier.Wake();

        Assert.That(async () => await runs.NextRun(), Throws.Nothing, "a run that failed must not stop the copier answering the next wake");
        await copier.StopAsync(CancellationToken.None);
        Assert.That(logger.Errors, Has.Count.EqualTo(2), "nothing registers AllowUnreleasedMigration, so each run with a started category fails and is logged");
    }

    static async Task RunToTheEnd(ServiceProvider services, IMigrationSourceFactory sourceFactory, MigrationCopierCoordinator coordinator, ErrorLogger logger)
    {
        using var copier = new OptionalCategoryCopier(services, sourceFactory, new StartedLifetime(), coordinator, logger);
        await copier.StartAsync(CancellationToken.None);
        await copier.ExecuteTask.WaitAsync(Patience);
        await copier.StopAsync(CancellationToken.None);
    }

    static async Task WaitUntil(Func<bool> condition)
    {
        using var patience = new CancellationTokenSource(Patience);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), patience.Token);
        }
    }

    static MigrationCheckpoint Checkpoint(string categoryId, MigrationCategoryState state) =>
        new(categoryId, state, null, 0, 0, null, null, null, null, null, null);

    sealed class Fixture
    {
        public Fixture()
        {
            Target = new InMemoryMigrationTarget(Store);
            Readiness = new InMemoryMigrationTargetReadiness(Clock);
            Coordinator = new MigrationCopierCoordinator(Clock);
            SourceFactory = new InMemoryMigrationSourceFactory(Source);
        }

        public FakeTimeProvider Clock { get; } = new();
        public InMemoryMigrationCheckpointStore Store { get; } = new();
        public InMemoryMigrationSource Source { get; } = new();
        public InMemoryMigrationTarget Target { get; }
        public InMemoryMigrationTargetReadiness Readiness { get; }
        public MigrationCopierCoordinator Coordinator { get; }
        public InMemoryMigrationSourceFactory SourceFactory { get; }
        public FakeDomainEvents DomainEvents { get; } = new();

        public ServiceProvider Services() =>
            new ServiceCollection()
                .AddSingleton<IMigrationCheckpointStore>(Store)
                .AddSingleton<IMigrationTarget>(Target)
                .AddSingleton<IMigrationTargetReadiness>(Readiness)
                .AddSingleton<TimeProvider>(Clock)
                .AddSingleton<AllowUnreleasedMigration>()
                .AddSingleton<ILogger<MigrationEngine>>(NullLogger<MigrationEngine>.Instance)
                .AddSingleton<IDomainEvents>(DomainEvents)
                .BuildServiceProvider();

        public async Task AbandonOptionalCategoriesExcept(params string[] categoryIds)
        {
            foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional && !categoryIds.Contains(category.Id)))
            {
                await Store.Upsert(MigrationOperatorCommands.AbandonedRow(category.Id, Clock.GetUtcNow().UtcDateTime));
            }
        }

        public async Task<string[]> SeedEventLog(int count)
        {
            var ids = Enumerable.Range(1, count).Select(index => $"EventLogItem/{index}").ToArray();
            Source.Seed(MigrationCategoryIds.EventLog, [.. ids.Select(id => new MigrationRow(id, new object(), new Dictionary<string, object>()))]);
            await Store.Upsert(MigrationOperatorCommands.StartRow(MigrationCategoryIds.EventLog, Clock.GetUtcNow().UtcDateTime, copiesFrom: null));
            return ids;
        }

        public void Cancel()
        {
            Readiness.CancelRequestedMarker = Clock.GetUtcNow().UtcDateTime;
            _ = Coordinator.StopRun(TimeSpan.Zero);
            Coordinator.SignalResume();
        }
    }

    // Each run starts by asking for the checkpoint store, so each request marks a run.
    sealed class RunCountingServices(IServiceProvider inner) : IServiceProvider
    {
        readonly Channel<bool> runs = Channel.CreateUnbounded<bool>();

        public object GetService(Type serviceType)
        {
            if (serviceType == typeof(IMigrationCheckpointStore))
            {
                runs.Writer.TryWrite(true);
            }

            return inner.GetService(serviceType);
        }

        public async Task NextRun() => await runs.Reader.ReadAsync().AsTask().WaitAsync(Patience);
    }

    sealed class ErrorLogger : ILogger<OptionalCategoryCopier>
    {
        public List<string> Errors { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }

    sealed class StartedLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => new(true);
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
