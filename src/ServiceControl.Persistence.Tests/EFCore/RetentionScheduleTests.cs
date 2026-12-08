namespace ServiceControl.Persistence.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.Entities;
using ServiceControl.Persistence.EFCore.Infrastructure;

// Fires the hosted sweeper through its own clock, so the tick does not also fire the sweepers of the tests running in parallel.
class RetentionScheduleTests : ErrorIngestionTestBase
{
    readonly SweeperLog sweeperLog = new();
    FakeTimeProvider clock;

    public RetentionScheduleTests()
    {
        var registerServices = RegisterServices;
        RegisterServices = services =>
        {
            registerServices(services);
            clock = new FakeTimeProvider(PersistenceTestsContext.FakeTime.GetUtcNow());
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<ILoggerProvider>(sweeperLog);
        };
    }

    [Test]
    public async Task The_hourly_sweep_stays_paused_until_every_category_is_finished_and_then_deletes()
    {
        await Store(new GroupCommentEntity { GroupId = "orphaned-group", Comment = "Raised with the shipping team" });
        await SetCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress);

        await WaitUntil(() =>
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            return Task.FromResult(sweeperLog.Messages.Any(message => message.Contains("paused")));
        }, "the first sweep to pause", TimeSpan.FromSeconds(60));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await FindGroupComment("orphaned-group"), Is.Not.Null);
            Assert.That(ServiceProvider.GetRequiredService<IRetentionSweeper>().GetStatus().LastStartedAt, Is.Null, "a paused tick is not a sweep");
        }

        clock.Advance(TimeSpan.FromHours(1));
        await WaitUntil(() => Task.FromResult(sweeperLog.Messages.Count(message => message.Contains("paused")) >= 2),
            "the next hourly sweep to pause", TimeSpan.FromSeconds(60));
        Assert.That(await FindGroupComment("orphaned-group"), Is.Not.Null);

        await SetCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete);
        clock.Advance(TimeSpan.FromHours(1));
        await WaitUntil(async () => await FindGroupComment("orphaned-group") is null, "the next hourly sweep to delete", TimeSpan.FromSeconds(60));

        Assert.That(sweeperLog.Messages.Count(message => message.Contains("paused")), Is.GreaterThanOrEqualTo(2));
    }

    sealed class SweeperLog : ILoggerProvider
    {
        readonly ConcurrentQueue<string> messages = new();

        public IReadOnlyList<string> Messages => [.. messages];

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(RetentionSweeper).FullName ? new Recorder(messages) : NullLogger.Instance;

        public void Dispose()
        {
        }

        sealed class Recorder(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
                messages.Enqueue(formatter(state, exception));
        }
    }
}
