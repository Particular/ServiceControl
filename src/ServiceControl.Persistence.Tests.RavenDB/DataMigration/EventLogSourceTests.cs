namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Raven.Client.Documents.Operations.Indexes;
using ServiceControl.Configuration;
using ServiceControl.EventLog;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.RavenDB;
using ServiceControl.Persistence.RavenDB.DataMigration;
using ServiceControl.Persistence.RavenDB.DataMigration.Readers;

[TestFixture]
class EventLogSourceTests : RavenMigrationSourceTestBase
{
    static readonly DateTime WindowStart = new(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);

    static readonly string IndexName = new EventLogItems_ByRaisedAt().IndexName;

    static MigrationCategory Registered => MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog);

    [Test]
    public async Task Reads_only_the_items_raised_at_or_after_the_window_start()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Descriptions(source, Registered, WindowStart), Is.EquivalentTo(new[] { "a day inside", "on the edge" }), "an item raised exactly at the window start is inside it");
            Assert.That(await source.Count(Registered, WindowStart), Is.EqualTo(2), "progress is measured against this count, so it has to apply the same window as Read");
        }
    }

    [Test]
    public async Task The_window_count_equals_the_rows_the_windowed_read_returns([Values] bool indexDisabled)
    {
        await SeedEitherSideOfTheWindow();

        if (indexDisabled)
        {
            await DocumentStore.Maintenance.SendAsync(new DisableIndexOperation(IndexName), TestContext.CurrentContext.CancellationToken);
        }

        var logger = new CapturingLogger();
        await using var lifecycle = await OpenLifecycle();
        await using var source = await OpenMigrationSource();
        var queries = 0;
        lifecycle.DocumentStore.GetRequestExecutor(((RavenPersisterSettings)PersistenceSettings).DatabaseName).OnBeforeRequest += (_, request) =>
        {
            if (new Uri(request.Url).AbsolutePath.EndsWith("/queries", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref queries);
            }
        };

        var count = await new EventLogReader(lifecycle, logger).Count(WindowStart, TestContext.CurrentContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.CurrentContext.CancellationToken);
        var read = await Descriptions(source, Registered, WindowStart);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(read.Length), "a total the copy never reaches leaves progress short of 100%, and one it passes goes over");
            Assert.That(read, Has.Length.EqualTo(2), "the count and the read have to agree on the window, not just on each other");

            if (!indexDisabled)
            {
                Assert.That(logger.Warnings, Is.Empty, "a working index must be trusted, or every count walks the whole event log");
                Assert.That(queries, Is.GreaterThanOrEqualTo(2), "the trust check queries the index once and a trusted count queries it once more, while a walk after a passing trust check gives 1");
            }
            else
            {
                Assert.That(logger.Warnings, Has.Some.Contains(IndexName).And.Contains("Disabled").And.Contains(MigrationCategoryIds.EventLog),
                    "an operator who sees a slow count has to be told which index to fix");
            }
        }
    }

    [Test]
    public async Task A_resumed_read_keeps_the_window()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();
        var first = (await CollectBatches(source, Registered, WindowStart, batchSize: 1)).First();
        var rest = await CollectBatches(source, Registered, WindowStart, resumeAfter: first.Cursor, batchSize: 1);

        Assert.That(first.Rows.Concat(rest.SelectMany(batch => batch.Rows)).Select(row => ((EventLogItem)row.Document).Description),
            Is.EquivalentTo(new[] { "a day inside", "on the edge" }));
    }

    [Test]
    public async Task Resumes_after_a_cursor_whose_item_has_been_deleted()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();
        var ids = (await CollectBatches(source, Registered)).SelectMany(batch => batch.Rows).Select(row => row.SourceId).ToArray();
        var cursor = (await CollectBatches(source, Registered, batchSize: 2)).First().Cursor;

        using (var session = DocumentStore.OpenAsyncSession())
        {
            session.Delete(cursor);
            await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
        }

        var logger = new CapturingLogger();
        await using var lifecycle = await OpenLifecycle();
        var resumed = new List<string>();

        await foreach (var batch in new EventLogReader(lifecycle, logger).Read(cursor, 100, TestContext.CurrentContext.CancellationToken))
        {
            resumed.AddRange(batch.Rows.Select(row => row.SourceId));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed, Is.EqualTo(ids.Skip(2)), "RavenDB expires event log items, so a copy interrupted long enough loses its cursor item, and refusing would leave only Abandon");
            Assert.That(logger.Warnings, Has.Exactly(1).Contains(MigrationCategoryIds.EventLog).And.Contains(cursor), "the warning is the only trace that the copy carried on past a missing item");
            Assert.That(logger.Warnings, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task The_registry_entry_with_no_window_reads_every_item()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Descriptions(source, Registered, null), Has.Length.EqualTo(4), "a row with no saved window copies everything RavenDB still holds");
            Assert.That(await source.Count(Registered, null), Is.EqualTo(4), "a row with no saved window counts everything it copies");
        }
    }

    [Test]
    public async Task An_empty_event_log_reads_nothing_and_counts_zero()
    {
        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Descriptions(source, Registered, WindowStart), Is.Empty);
            Assert.That(await source.Count(Registered, WindowStart), Is.Zero);
        }
    }

    // The newest item is seeded last and the stream walks in id order, so nothing here depends on which item comes first.
    async Task SeedEitherSideOfTheWindow()
    {
        await Seed("a second too old", WindowStart.AddSeconds(-1));
        await Seed("on the edge", WindowStart);
        await Seed("a month too old", WindowStart.AddDays(-30));
        await Seed("a day inside", WindowStart.AddDays(1));
        await CompleteDatabaseOperation();
    }

    async Task<RavenReadOnlySourceLifecycle> OpenLifecycle()
    {
        var lifecycle = new RavenReadOnlySourceLifecycle((RavenPersisterSettings)PersistenceSettings, new SettingsRootNamespace("ServiceControl"));
        await lifecycle.Open(TestContext.CurrentContext.CancellationToken);
        return lifecycle;
    }

    static async Task<string[]> Descriptions(IMigrationSource source, MigrationCategory category, DateTime? copiesFrom) =>
        [.. (await CollectBatches(source, category, copiesFrom)).SelectMany(batch => batch.Rows).Select(row => ((EventLogItem)row.Document).Description)];

    Task Seed(string description, DateTime raisedAt) =>
        EventLogDataStore.Add(new EventLogItem
        {
            Description = description,
            Severity = Severity.Error,
            RaisedAt = raisedAt,
            RelatedTo = ["FailedMessages/1"],
            Category = "MessageFailures",
            EventType = "MessageFailed"
        });

    sealed class CapturingLogger : ILogger<EventLogReader>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
