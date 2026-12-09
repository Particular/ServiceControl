namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Raven.Client;
using Raven.Client.Documents.Commands;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Operations.Indexes;
using ServiceControl.Configuration;
using ServiceControl.EventLog;
using ServiceControl.MessageFailures;
using ServiceControl.MessageFailures.Api;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.RavenDB;
using ServiceControl.Persistence.RavenDB.DataMigration;
using ServiceControl.Persistence.RavenDB.DataMigration.Readers;

[TestFixture]
class NewestFirstStreamTests : RavenMigrationSourceTestBase
{
    static readonly DateTime Instant = new DateTime(2026, 11, 3, 10, 15, 0, DateTimeKind.Utc).AddTicks(1234567);
    static readonly string EventLogIndexName = new EventLogItems_ByRaisedAt().IndexName;
    static readonly string FailedMessageIndexName = new FailedMessageViewIndex().IndexName;
    static readonly MigrationCategory ArchivedAndResolved = MigrationCategoryRegistry.Find(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

    static readonly NewestFirstField<FailedMessage> LastModified = NewestFirstField<FailedMessage>.Ticks(
        nameof(FailedMessageViewIndex.SortAndFilterOptions.LastModified),
        result => FailedMessageStream.ReadMetadataDate(result, Constants.Documents.Metadata.LastModified)!.Value.Ticks);

    string DatabaseName => ((RavenPersisterSettings)PersistenceSettings).DatabaseName;

    [TestCase(SearchEngineType.Lucene)]
    [TestCase(SearchEngineType.Corax)]
    public async Task Resumes_from_every_cursor_with_no_row_repeated_or_skipped_across_equal_instants(SearchEngineType engine)
    {
        await UseSearchEngine(engine);
        var instants = new[] { Instant.AddTicks(1), Instant, Instant.AddTicks(-1) };
        var items = await SeedEventLog([.. Enumerable.Range(0, 45).Select(position => (instants[position % 3], $"EventLogItems/{position * 7919 % 1000:D4}"))]);

        var read = new List<string>();
        MigrationDateCursor? cursor = null;

        // Every batch is read by a fresh call, as a restart after each commit would.
        while ((await WalkEventLog(cursor, copiesFrom: null, batchSize: 7)).FirstOrDefault() is { } batch)
        {
            var next = MigrationDateCursor.Parse(batch.Cursor);
            Assert.That(next, Is.Not.EqualTo(cursor), "a resume that hands back the batch it resumed after never ends");
            read.AddRange(batch.Rows.Select(row => row.SourceId));
            cursor = next;
        }

        Assert.That(read, Is.EqualTo(InWalkOrder(items)), "a batch boundary inside a run of equal instants neither repeats nor skips a row");
    }

    [TestCase(SearchEngineType.Lucene)]
    [TestCase(SearchEngineType.Corax)]
    public async Task Stops_before_the_first_row_older_than_copies_from_and_includes_one_on_it(SearchEngineType engine)
    {
        await UseSearchEngine(engine);
        await SeedEventLog(
            (Instant.AddSeconds(1), "EventLogItems/0001"),
            (Instant, "EventLogItems/0002"),
            (Instant, "EventLogItems/0003"),
            (Instant.AddTicks(-1), "EventLogItems/0004"),
            (Instant.AddDays(-1), "EventLogItems/0005"));

        var batches = await WalkEventLog(resumeAfter: null, copiesFrom: Instant);

        Assert.That(RowIds(batches), Is.EqualTo(new[] { "EventLogItems/0001", "EventLogItems/0003", "EventLogItems/0002" }), "a row on the date is in range and a row one tick older is not");
    }

    [Test]
    public async Task An_earlier_copies_from_continues_from_the_cursor_without_rereading()
    {
        var items = await SeedEventLog([.. Enumerable.Range(1, 6).Select(day => (Instant.AddDays(-day), $"EventLogItems/{day:D4}"))]);

        var toTheFirstDate = await WalkEventLog(resumeAfter: null, copiesFrom: Instant.AddDays(-3));
        var further = await WalkEventLog(MigrationDateCursor.Parse(toTheFirstDate.Last().Cursor), copiesFrom: Instant.AddDays(-5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RowIds(toTheFirstDate), Is.EqualTo(InWalkOrder(items).Take(3)));
            Assert.That(RowIds(further), Is.EqualTo(InWalkOrder(items).Skip(3).Take(2)), "nothing already walked is read again");
        }
    }

    [Test]
    public async Task Hands_back_a_batch_at_the_walk_limit_with_a_date_cursor()
    {
        var items = InWalkOrder(await SeedEventLog([.. Enumerable.Range(1, 7).Select(minute => (Instant.AddMinutes(-minute), $"EventLogItems/{minute:D4}"))]));

        var batches = await WalkEventLog(resumeAfter: null, copiesFrom: null, batchSize: 2, maxDocumentsWalkedPerBatch: 3, project: _ => null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(batches.Select(batch => MigrationDateCursor.Parse(batch.Cursor).SourceId), Is.EqualTo(new[] { items[2], items[5], items[6] }), "a stretch of documents that make no row still commits once per walk limit, plus the tail");
            Assert.That(batches.Select(batch => MigrationDateCursor.Parse(batch.Cursor).At), Is.EqualTo(new[] { Instant.AddMinutes(-3), Instant.AddMinutes(-6), Instant.AddMinutes(-7) }));
            Assert.That(batches.SelectMany(batch => batch.Rows), Is.Empty);
        }
    }

    [Test]
    public async Task Does_not_return_a_document_deleted_while_indexing_is_stopped()
    {
        await SeedEventLog((Instant, "EventLogItems/0001"), (Instant.AddDays(-1), "EventLogItems/0002"), (Instant.AddDays(-2), "EventLogItems/0003"));
        await DocumentStore.Maintenance.SendAsync(new StopIndexingOperation(), TestContext.CurrentContext.CancellationToken);

        await DeleteDocument("EventLogItems/0002");
        var walking = WalkEventLog(resumeAfter: null, copiesFrom: null);
        var finishedWhileStale = await Task.WhenAny(walking, Task.Delay(TimeSpan.FromSeconds(3), TestContext.CurrentContext.CancellationToken)) == walking;

        await DocumentStore.Maintenance.SendAsync(new StartIndexingOperation(), TestContext.CurrentContext.CancellationToken);
        var batches = await walking.WaitAsync(TimeSpan.FromSeconds(60), TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finishedWhileStale, Is.False, "a walk waits until the index has caught up, because a stream does not");
            Assert.That(RowIds(batches), Is.EqualTo(new[] { "EventLogItems/0001", "EventLogItems/0003" }));
        }
    }

    [Test]
    public async Task Stops_waiting_for_an_index_that_has_not_caught_up_within_the_limit()
    {
        await SeedEventLog((Instant, "EventLogItems/0001"), (Instant.AddDays(-1), "EventLogItems/0002"));
        await DocumentStore.Maintenance.SendAsync(new StopIndexingOperation(), TestContext.CurrentContext.CancellationToken);
        await DeleteDocument("EventLogItems/0002");

        await using var lifecycle = await OpenLifecycle();
        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() =>
            RavenDocumentStream.WaitUntilCaughtUp(lifecycle, MigrationCategoryIds.EventLog, DatabaseName, EventLogIndexName, TimeSpan.FromSeconds(2), TestContext.CurrentContext.CancellationToken));

        await DocumentStore.Maintenance.SendAsync(new StartIndexingOperation(), TestContext.CurrentContext.CancellationToken);

        Assert.That(refusal.Message, Does.Contain(EventLogIndexName).And.Contain(DatabaseName).And.Contain(MigrationCategoryIds.EventLog).And.Contain("Resume the copy"),
            "an index that never catches up would otherwise leave the category copying with no error");
    }

    [Test]
    public async Task Refuses_to_walk_a_missing_index_naming_it_and_the_remedy()
    {
        await SeedEventLog((Instant, "EventLogItems/0001"));
        await DocumentStore.Maintenance.SendAsync(new DeleteIndexOperation(EventLogIndexName), TestContext.CurrentContext.CancellationToken);

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => WalkEventLog(resumeAfter: null, copiesFrom: null));

        Assert.That(refusal.Message, Does.Contain(EventLogIndexName).And.Contain(DatabaseName).And.Contain(MigrationCategoryIds.EventLog).And.Contain($"abandon {MigrationCategoryIds.EventLog}"),
            "the read-only source cannot deploy the index, and ServiceControl cannot go back to RavenDB once it has opened on SQL");
    }

    [Test]
    public async Task Refuses_to_walk_an_index_deployed_with_another_map()
    {
        await DocumentStore.Maintenance.SendAsync(new DeleteIndexOperation(EventLogIndexName), TestContext.CurrentContext.CancellationToken);
        await DocumentStore.Maintenance.SendAsync(new PutIndexesOperation(new IndexDefinition
        {
            Name = EventLogIndexName,
            Maps = ["from doc in docs.EventLogItems select new { doc.RaisedAt, doc.Severity }"]
        }), TestContext.CurrentContext.CancellationToken);
        await SeedEventLog((Instant, "EventLogItems/0001"));

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => WalkEventLog(resumeAfter: null, copiesFrom: null));

        Assert.That(refusal.Message, Does.Contain(EventLogIndexName).And.Contain("deployed by another version"), "an index another version deployed may not order or hold what this build expects");
    }

    [TestCase(IndexState.Disabled)]
    [TestCase(IndexState.Error)]
    public async Task Refuses_to_walk_an_errored_or_disabled_index(IndexState state)
    {
        if (state == IndexState.Disabled)
        {
            await SeedArchived(2);
            await DocumentStore.Maintenance.SendAsync(new DisableIndexOperation(FailedMessageIndexName), TestContext.CurrentContext.CancellationToken);
        }
        else
        {
            var unindexable = new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived);
            unindexable.ProcessingAttempts.Single().MessageMetadata["TimeSent"] = "garbage";
            await SeedFailedMessage(unindexable);
            await DocumentStore.WaitForIndexingAllowingErrorsAsync(TestContext.CurrentContext.CancellationToken);
        }

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => WalkArchivedAndResolved(resumeAfter: null, copiesFrom: null).WaitAsync(TimeSpan.FromSeconds(30), TestContext.CurrentContext.CancellationToken));

        Assert.That(refusal.Message, Does.Contain(FailedMessageIndexName).And.Contain(state.ToString()).And.Contain(ArchivedAndResolved.Id), "an errored or disabled index never catches up, so waiting for it would stall the copy for good");
    }

    [Test]
    public async Task Refuses_to_walk_an_index_that_holds_fewer_documents_than_the_collection()
    {
        await SeedArchived(3);
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage((FailedMessageStatus)99));
        await CompleteDatabaseOperation();

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => WalkArchivedAndResolved(resumeAfter: null, copiesFrom: null));

        Assert.That(refusal.Message, Does.Contain($"holds 3 of the 4 documents in {FailedMessageIdGenerator.CollectionName}").And.Contain(ArchivedAndResolved.Id),
            "a document the index does not count among the copied ones would be left out of the walk without a trace");
    }

    [TestCase(SearchEngineType.Lucene)]
    [TestCase(SearchEngineType.Corax)]
    public async Task Walks_failed_messages_newest_first_by_their_last_modified_ticks(SearchEngineType engine)
    {
        await UseSearchEngine(engine);
        var archived = await SeedArchived(10);
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved));
        await CompleteDatabaseOperation();
        var expected = archived.OrderByDescending(item => item.At).ThenByDescending(item => item.Id.ToLowerInvariant(), StringComparer.Ordinal).ToList();

        var read = new List<string>();
        MigrationDateCursor? cursor = null;

        while ((await WalkArchivedAndResolved(cursor, copiesFrom: null, batchSize: 3)).FirstOrDefault() is { } batch)
        {
            read.AddRange(batch.Rows.Select(row => row.SourceId));
            cursor = MigrationDateCursor.Parse(batch.Cursor);
        }

        var fromTheFifth = await WalkArchivedAndResolved(resumeAfter: null, copiesFrom: expected[4].At);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(read, Is.EqualTo(expected.Select(item => item.Id)), "the cursor's ticks must equal what the index holds, or a resume repeats or skips rows");
            Assert.That(RowIds(fromTheFifth), Is.EqualTo(expected.Where(item => item.At >= expected[4].At).Select(item => item.Id)), "a document on the date's exact tick is in range");
        }
    }

    async Task UseSearchEngine(SearchEngineType engine)
    {
        if (engine == SearchEngineType.Corax)
        {
            foreach (var index in new AbstractIndexCreationTask[] { new EventLogItems_ByRaisedAt(), new FailedMessageViewIndex() })
            {
                await DocumentStore.Maintenance.SendAsync(new DeleteIndexOperation(index.IndexName), TestContext.CurrentContext.CancellationToken);
                index.Configuration["Indexing.Static.SearchEngineType"] = SearchEngineType.Corax.ToString();
                await index.ExecuteAsync(DocumentStore, token: TestContext.CurrentContext.CancellationToken);
            }
        }

        foreach (var indexName in new[] { EventLogIndexName, FailedMessageIndexName })
        {
            var used = (await DocumentStore.Maintenance.SendAsync(new GetIndexStatisticsOperation(indexName), TestContext.CurrentContext.CancellationToken)).SearchEngineType;
            Assert.That(used, Is.EqualTo(engine), $"the test proves nothing about {engine} if {indexName} runs on another engine");
        }
    }

    async Task<List<(DateTime At, string Id)>> SeedEventLog(params (DateTime At, string Id)[] items)
    {
        using (var session = DocumentStore.OpenAsyncSession())
        {
            foreach (var (at, id) in items)
            {
                await session.StoreAsync(new EventLogItem { RaisedAt = at, Category = "Migration", EventType = "Seeded", Description = id }, id);
            }

            await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
        }

        await CompleteDatabaseOperation();

        return [.. items];
    }

    // Saved in one transaction so that several share one @last-modified, which tests the ticks path on equal instants too.
    async Task<List<(DateTime At, string Id)>> SeedArchived(int count)
    {
        var messages = Enumerable.Range(0, count)
            .Select(position => new IngestedFailure().ToFailedMessage(position % 2 == 0 ? FailedMessageStatus.Archived : FailedMessageStatus.Resolved))
            .ToList();

        using (var session = DocumentStore.OpenAsyncSession())
        {
            foreach (var message in messages)
            {
                message.Id = FailedMessageIdGenerator.MakeDocumentId(message.UniqueMessageId);
                await session.StoreAsync(message);
            }

            await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
        }

        await DocumentStore.WaitForIndexingAllowingErrorsAsync(TestContext.CurrentContext.CancellationToken);

        using (var session = DocumentStore.OpenAsyncSession())
        {
            var stored = await session.LoadAsync<FailedMessage>(messages.Select(message => message.Id), TestContext.CurrentContext.CancellationToken);

            return [.. stored.Values.Select(message => (LastModifiedOf(session.Advanced.GetMetadataFor(message)[Constants.Documents.Metadata.LastModified]), message.Id))];
        }
    }

    static DateTime LastModifiedOf(object value) =>
        DateTime.Parse(value.ToString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    async Task DeleteDocument(string id)
    {
        using var session = DocumentStore.OpenAsyncSession();
        session.Delete(id);
        await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
    }

    async Task<RavenReadOnlySourceLifecycle> OpenLifecycle()
    {
        var lifecycle = new RavenReadOnlySourceLifecycle((RavenPersisterSettings)PersistenceSettings, new SettingsRootNamespace("ServiceControl"));
        await lifecycle.Open(TestContext.CurrentContext.CancellationToken);
        return lifecycle;
    }

    async Task<List<MigrationBatch>> WalkEventLog(MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize = 100, int maxDocumentsWalkedPerBatch = RavenDocumentStream.MaxDocumentsWalkedPerBatch, Func<StreamResult<EventLogItem>, MigrationRow> project = null)
    {
        await using var lifecycle = await OpenLifecycle();

        return await Collect(RavenDocumentStream.NewestFirst<EventLogItem, EventLogItems_ByRaisedAt, EventLogItem>(
            lifecycle, MigrationCategoryIds.EventLog, DatabaseName, EventLogReader.Collection, EventLogReader.Field, query => query, query => query,
            resumeAfter, copiesFrom, batchSize, maxDocumentsWalkedPerBatch, project ?? (result => RavenDocumentStream.WholeDocument(result)), TestContext.CurrentContext.CancellationToken));
    }

    async Task<List<MigrationBatch>> WalkArchivedAndResolved(MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize = 100)
    {
        await using var lifecycle = await OpenLifecycle();

        return await Collect(RavenDocumentStream.NewestFirst<FailedMessageViewIndex.SortAndFilterOptions, FailedMessageViewIndex, FailedMessage>(
            lifecycle, ArchivedAndResolved.Id, DatabaseName, FailedMessageIdGenerator.CollectionName, LastModified,
            query => query.WhereIn(nameof(FailedMessage.Status), StatusValues(MigrationCategoryRegistry.ArchivedAndResolvedStatuses)),
            query => query.WhereIn(nameof(FailedMessage.Status), StatusValues(FailedMessageStream.CopiedStatuses)),
            resumeAfter, copiesFrom, batchSize, RavenDocumentStream.MaxDocumentsWalkedPerBatch, RavenDocumentStream.WholeDocument, TestContext.CurrentContext.CancellationToken));
    }

    static async Task<List<MigrationBatch>> Collect(IAsyncEnumerable<MigrationBatch> batches)
    {
        var collected = new List<MigrationBatch>();

        await foreach (var batch in batches)
        {
            collected.Add(batch);
        }

        return collected;
    }

    static object[] StatusValues(IEnumerable<FailedMessageStatus> statuses) => [.. statuses.Select(status => (object)(int)status)];

    static IEnumerable<string> RowIds(IEnumerable<MigrationBatch> batches) => batches.SelectMany(batch => batch.Rows).Select(row => row.SourceId);

    static List<string> InWalkOrder(IEnumerable<(DateTime At, string Id)> items) =>
        [.. items.OrderByDescending(item => item.At).ThenByDescending(item => item.Id, StringComparer.Ordinal).Select(item => item.Id)];
}
