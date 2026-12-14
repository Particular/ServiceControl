namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.EventLog;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class EventLogSourceTests : RavenMigrationSourceTestBase
{
    static readonly DateTime WindowStart = new(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);

    static MigrationCategory Registered => MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog);

    [Test]
    public async Task Reads_only_the_items_raised_at_or_after_the_window_start()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Descriptions(source, Registered, WindowStart), Is.EquivalentTo(new[] { "a day inside", "on the edge" }), "an item raised exactly at the window start is inside it");
            Assert.That(await source.EstimateCount(Registered, WindowStart), Is.EqualTo(2), "progress is measured against this estimate, so it has to apply the same date as the walk");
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
    public async Task The_registry_entry_with_no_window_reads_every_item()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Descriptions(source, Registered, null), Has.Length.EqualTo(4), "a row with no saved window copies everything RavenDB still holds");
            Assert.That(await source.Count(Registered), Is.EqualTo(4), "a row with no saved window counts everything it copies");
        }
    }

    [Test]
    public async Task An_empty_event_log_reads_nothing_and_counts_zero()
    {
        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await Descriptions(source, Registered, WindowStart), Is.Empty);
            Assert.That(await source.EstimateCount(Registered, WindowStart), Is.Zero);
        }
    }

    async Task SeedEitherSideOfTheWindow()
    {
        await Seed("a second too old", WindowStart.AddSeconds(-1));
        await Seed("on the edge", WindowStart);
        await Seed("a month too old", WindowStart.AddDays(-30));
        await Seed("a day inside", WindowStart.AddDays(1));
        await CompleteDatabaseOperation();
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
}
