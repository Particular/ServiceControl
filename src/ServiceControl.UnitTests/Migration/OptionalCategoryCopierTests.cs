namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using ServiceControl.Migration;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;

[TestFixture]
class OptionalCategoryCopierTests
{
    [Test]
    public async Task A_persister_without_checkpoints_needs_no_source_or_target()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        await RunOnePass(services);
    }

    [Test]
    public async Task A_database_that_never_migrated_needs_no_source_or_target()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IMigrationCheckpointStore>(new InMemoryMigrationCheckpointStore())
            .BuildServiceProvider();
        await RunOnePass(services);
    }

    [TestCase(MigrationCategoryState.Complete)]
    [TestCase(MigrationCategoryState.Abandoned)]
    [TestCase(MigrationCategoryState.Halted)]
    [TestCase(MigrationCategoryState.CompleteWithErrors)]
    public async Task A_finished_or_failed_optional_category_does_not_open_the_source(MigrationCategoryState state)
    {
        var store = new InMemoryMigrationCheckpointStore();
        var checkpoint = await store.Upsert(new MigrationCheckpoint(MigrationCategoryIds.EventLog, state, null, 0, 0, null, null, null, null, null, null));
        using var services = new ServiceCollection().AddSingleton<IMigrationCheckpointStore>(store).BuildServiceProvider();
        await RunOnePass(services);
        Assert.That(await store.Read(checkpoint.CategoryId), Is.EqualTo(checkpoint));
    }

    [Test]
    public async Task A_wake_runs_another_pass()
    {
        using var services = new ServiceCollection()
            .AddSingleton<IMigrationCheckpointStore>(new InMemoryMigrationCheckpointStore())
            .BuildServiceProvider();
        var passes = new PassCountingServices(services);
        using var copier = new OptionalCategoryCopier(passes, null, new StartedLifetime(), new ErrorLogger());
        await copier.StartAsync(CancellationToken.None);
        await passes.NextPass();

        copier.Wake();

        Assert.That(async () => await passes.NextPass(), Throws.Nothing, "a wake after the first pass runs a second one");
        await copier.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_failed_pass_is_logged_and_the_next_wake_still_runs_one()
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(new MigrationCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted, null, 0, 0, null, null, null, null, null, null));
        using var services = new ServiceCollection().AddSingleton<IMigrationCheckpointStore>(store).BuildServiceProvider();
        var passes = new PassCountingServices(services);
        var logger = new ErrorLogger();
        using var copier = new OptionalCategoryCopier(passes, null, new StartedLifetime(), logger);
        await copier.StartAsync(CancellationToken.None);
        await passes.NextPass();

        copier.Wake();

        Assert.That(async () => await passes.NextPass(), Throws.Nothing, "a pass that failed must not stop the copier answering the next wake");
        await copier.StopAsync(CancellationToken.None);
        // Nothing here registers AllowUnreleasedMigration or a target, so each pass with a pending row fails.
        Assert.That(logger.Errors, Has.Count.EqualTo(2), "each failed pass is logged");
    }

    static async Task RunOnePass(ServiceProvider services)
    {
        var logger = new ErrorLogger();
        var passes = new PassCountingServices(services);
        using var copier = new OptionalCategoryCopier(passes, null, new StartedLifetime(), logger);
        await copier.StartAsync(CancellationToken.None);
        await passes.NextPass();
        // Stopping waits for the pass to end, because the pass does not stop for the token until it waits for a wake.
        await copier.StopAsync(CancellationToken.None);
        Assert.That(logger.Errors, Is.Empty, "an idle copier must not attempt to resolve or open a source or target");
    }

    // Each pass starts by asking for the checkpoint store, so each request marks a pass.
    sealed class PassCountingServices(IServiceProvider inner) : IServiceProvider
    {
        readonly Channel<bool> passes = Channel.CreateUnbounded<bool>();

        public object GetService(Type serviceType)
        {
            if (serviceType == typeof(IMigrationCheckpointStore))
            {
                passes.Writer.TryWrite(true);
            }

            return inner.GetService(serviceType);
        }

        public async Task NextPass() => await passes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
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
