namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Raven.Client;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Operations.Indexes;
using ServiceControl.EventLog;
using ServiceControl.MessageFailures;
using ServiceControl.MessageFailures.Api;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.RavenDB;

[TestFixture]
class EstimateCountTests : RavenMigrationSourceTestBase
{
    static readonly MigrationCategory ArchivedAndResolved = MigrationCategoryRegistry.Find(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);
    static readonly MigrationCategory Unresolved = MigrationCategoryRegistry.Find(MigrationCategoryIds.UnresolvedFailedMessages);
    static readonly MigrationCategory GroupComments = MigrationCategoryRegistry.Find(MigrationCategoryIds.GroupComments);
    static readonly MigrationCategory EventLog = MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog);
    static readonly string EventLogIndexName = new EventLogItems_ByRaisedAt().IndexName;
    static readonly string FailedMessageIndexName = new FailedMessageViewIndex().IndexName;
    static readonly TimeSpan LongestEventRetention = TimeSpan.FromDays(201);

    [TestCase(SearchEngineType.Lucene)]
    [TestCase(SearchEngineType.Corax)]
    public async Task Estimates_the_archived_and_resolved_messages_from_copies_from(SearchEngineType engine)
    {
        await UseSearchEngine(engine, new FailedMessageViewIndex());
        var archived = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        var resolved = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Resolved));
        var unresolved = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved));
        await CompleteDatabaseOperation();
        var newest = await NewestLastModified(archived.Id, resolved.Id, unresolved.Id);

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await source.EstimateCount(ArchivedAndResolved, null), Is.EqualTo(2), "the unresolved message shares the collection but belongs to another category");
            Assert.That(await source.EstimateCount(ArchivedAndResolved, newest.AddTicks(1)), Is.Zero, "every message was last modified before the date");
            Assert.That(await source.EstimateCount(ArchivedAndResolved, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)), Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Estimates_the_event_log_from_copies_from()
    {
        var raisedAt = new DateTime(2026, 11, 3, 10, 15, 0, DateTimeKind.Utc);
        await SeedEventLog([raisedAt.AddDays(-1), raisedAt, raisedAt.AddDays(1)]);

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await source.EstimateCount(EventLog, null), Is.EqualTo(3));
            Assert.That(await source.EstimateCount(EventLog, raisedAt), Is.EqualTo(2), "an item raised on the date is in range, as the walk reads it");
        }
    }

    [Test]
    public async Task Estimates_the_event_log_from_the_collection_when_its_index_is_missing_and_the_date_cuts_nothing()
    {
        await SeedEventLog([DateTime.UtcNow, DateTime.UtcNow]);
        await DocumentStore.Maintenance.SendAsync(new DeleteIndexOperation(EventLogIndexName), TestContext.CurrentContext.CancellationToken);

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await source.EstimateCount(EventLog, null), Is.EqualTo(2), "a database last run before the index existed still gets a total");
            Assert.That(await source.EstimateCount(EventLog, DateTime.UtcNow - LongestEventRetention), Is.EqualTo(2), "RavenDB holds nothing older than the retention period, so a date before it cuts nothing");
            Assert.That(await source.EstimateCount(EventLog, DateTime.UtcNow), Is.Null, "the collection cannot say how many items a later date leaves");
        }
    }

    [Test]
    public async Task A_stale_index_gives_no_estimate()
    {
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        await SeedEventLog([DateTime.UtcNow]);
        await DocumentStore.Maintenance.SendAsync(new StopIndexingOperation(), TestContext.CurrentContext.CancellationToken);
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        await SeedEventLog([DateTime.UtcNow], waitForIndexing: false);

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await source.EstimateCount(ArchivedAndResolved, null), Is.Null, "an index behind its collection can report near zero");
            Assert.That(await source.EstimateCount(EventLog, null), Is.Null);
        }

        await DocumentStore.Maintenance.SendAsync(new StartIndexingOperation(), TestContext.CurrentContext.CancellationToken);
    }

    [Test]
    public async Task A_disabled_index_gives_no_estimate()
    {
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        await CompleteDatabaseOperation();
        await DocumentStore.Maintenance.SendAsync(new DisableIndexOperation(FailedMessageIndexName), TestContext.CurrentContext.CancellationToken);

        await using var source = await OpenMigrationSource();

        Assert.That(await source.EstimateCount(ArchivedAndResolved, null), Is.Null);
    }

    [Test]
    public async Task Estimates_the_unresolved_messages_whatever_their_age()
    {
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.RetryIssued));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        await CompleteDatabaseOperation();

        await using var source = await OpenMigrationSource();

        Assert.That(await source.EstimateCount(Unresolved, null), Is.EqualTo(2), "the other statuses share the collection but belong to other categories");
    }

    [Test]
    public async Task Estimates_the_group_comments_from_the_collection()
    {
        await GroupsStore.EditComment("group-1", "Known issue");
        await GroupsStore.EditComment("group-2", "");
        await CompleteDatabaseOperation();

        await using var source = await OpenMigrationSource();

        Assert.That(await source.EstimateCount(GroupComments, null), Is.EqualTo(2));
    }

    [Test]
    public async Task A_database_with_no_group_comments_estimates_zero()
    {
        await using var source = await OpenMigrationSource();

        Assert.That(await source.EstimateCount(GroupComments, null), Is.Zero);
    }

    [Test]
    public async Task A_stale_or_disabled_index_gives_no_estimate_for_the_unresolved_messages()
    {
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved));
        await CompleteDatabaseOperation();
        await DocumentStore.Maintenance.SendAsync(new DisableIndexOperation(FailedMessageIndexName), TestContext.CurrentContext.CancellationToken);

        await using var source = await OpenMigrationSource();

        Assert.That(await source.EstimateCount(Unresolved, null), Is.Null);
    }

    [Test]
    public async Task A_category_without_a_cheap_count_has_no_estimate()
    {
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved));
        await CompleteDatabaseOperation();

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await source.EstimateCount(MigrationCategoryRegistry.Find(MigrationCategoryIds.RecentAndRetriedFailedMessages), null), Is.Null);
            Assert.That(await source.EstimateCount(MigrationCategoryRegistry.Find(MigrationCategoryIds.KnownEndpoints), null), Is.Null);
        }
    }

    async Task UseSearchEngine(SearchEngineType engine, params AbstractIndexCreationTask[] indexes)
    {
        foreach (var index in indexes)
        {
            if (engine == SearchEngineType.Corax)
            {
                await DocumentStore.Maintenance.SendAsync(new DeleteIndexOperation(index.IndexName), TestContext.CurrentContext.CancellationToken);
                index.Configuration["Indexing.Static.SearchEngineType"] = SearchEngineType.Corax.ToString();
                await index.ExecuteAsync(DocumentStore, token: TestContext.CurrentContext.CancellationToken);
            }

            var used = (await DocumentStore.Maintenance.SendAsync(new GetIndexStatisticsOperation(index.IndexName), TestContext.CurrentContext.CancellationToken)).SearchEngineType;
            Assert.That(used, Is.EqualTo(engine), $"the test proves nothing about {engine} if {index.IndexName} runs on another engine");
        }
    }

    async Task SeedEventLog(DateTime[] raisedAt, bool waitForIndexing = true)
    {
        using (var session = DocumentStore.OpenAsyncSession())
        {
            foreach (var at in raisedAt)
            {
                await session.StoreAsync(new EventLogItem { RaisedAt = at, Category = "Migration", EventType = "Seeded" }, $"EventLogItems/{Guid.NewGuid():N}");
            }

            await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
        }

        if (waitForIndexing)
        {
            await CompleteDatabaseOperation();
        }
    }

    async Task<DateTime> NewestLastModified(params string[] ids)
    {
        using var session = DocumentStore.OpenAsyncSession();
        var messages = (await session.LoadAsync<FailedMessage>(ids, TestContext.CurrentContext.CancellationToken)).Values;

        return messages.Max(message => DateTime.Parse(session.Advanced.GetMetadataFor(message)[Constants.Documents.Metadata.LastModified].ToString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal));
    }
}
