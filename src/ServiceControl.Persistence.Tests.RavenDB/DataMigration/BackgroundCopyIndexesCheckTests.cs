namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Operations.Indexes;
using ServiceControl.EventLog;
using ServiceControl.MessageFailures;
using ServiceControl.MessageFailures.Api;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.RavenDB;

class BackgroundCopyIndexesCheckTests : RavenMigrationSourceTestBase
{
    static readonly string EventLogIndexName = new EventLogItems_ByRaisedAt().IndexName;
    static readonly string FailedMessageIndexName = new FailedMessageViewIndex().IndexName;

    [Test]
    public async Task Refuses_a_missing_index_and_says_to_start_ServiceControl_on_RavenDB()
    {
        await DocumentStore.Maintenance.SendAsync(new DeleteIndexOperation(EventLogIndexName), TestContext.CurrentContext.CancellationToken);
        await using var source = await OpenMigrationSource();

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => Check(source).Run(TestContext.CurrentContext.CancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.Message, Does.Contain(EventLogIndexName).And.Contain(MigrationCategoryIds.EventLog));
            Assert.That(refusal.Message, Does.Contain("Start ServiceControl on RavenDB").And.Contain("--start-data-migration again"));
            Assert.That(refusal.Message, Does.Not.Contain("abandon"), "the operator can still fix the index before the migration starts");
        }
    }

    [TestCase(IndexState.Disabled)]
    [TestCase(IndexState.Error)]
    public async Task Refuses_an_errored_or_disabled_index_and_says_to_fix_it_in_RavenDB_Studio(IndexState state)
    {
        if (state == IndexState.Disabled)
        {
            await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
            await CompleteDatabaseOperation();
            await DocumentStore.Maintenance.SendAsync(new DisableIndexOperation(FailedMessageIndexName), TestContext.CurrentContext.CancellationToken);
        }
        else
        {
            var unindexable = new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived);
            unindexable.ProcessingAttempts.Single().MessageMetadata["TimeSent"] = "garbage";
            await SeedFailedMessage(unindexable);
            await DocumentStore.WaitForIndexingAllowingErrorsAsync(TestContext.CurrentContext.CancellationToken);
        }

        await using var source = await OpenMigrationSource();

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => Check(source).Run(TestContext.CurrentContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.CurrentContext.CancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.Message, Does.Contain(FailedMessageIndexName).And.Contain(state.ToString()).And.Contain(MigrationCategoryIds.ArchivedAndResolvedFailedMessages));
            Assert.That(refusal.Message, Does.Contain("RavenDB Studio").And.Contain("--start-data-migration again"));
        }
    }

    [Test]
    public async Task Refuses_an_index_that_holds_fewer_documents_than_the_collection()
    {
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage((FailedMessageStatus)99));
        await CompleteDatabaseOperation();
        await using var source = await OpenMigrationSource();

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => Check(source).Run(TestContext.CurrentContext.CancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal.Message, Does.Contain($"holds 1 of the 2 documents in {FailedMessageIdGenerator.CollectionName}"));
            Assert.That(refusal.Message, Does.Contain("Fix them in RavenDB").And.Contain("--start-data-migration again"));
            Assert.That(refusal.Message, Does.Not.Contain("abandon"), "no optional category can be abandoned before the migration starts");
        }
    }

    [Test]
    public async Task Passes_a_stale_index_without_waiting_and_says_the_background_copy_waits_for_it()
    {
        await DocumentStore.Maintenance.SendAsync(new StopIndexingOperation(), TestContext.CurrentContext.CancellationToken);

        try
        {
            using (var session = DocumentStore.OpenAsyncSession())
            {
                await session.StoreAsync(new EventLogItem { RaisedAt = DateTime.UtcNow, Category = "Migration", EventType = "Seeded", Description = "stale" }, "EventLogItems/0001");
                await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
            }

            await using var source = await OpenMigrationSource();
            var check = Check(source);

            await check.Run(TestContext.CurrentContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.CurrentContext.CancellationToken);

            Assert.That(check.CheckedAgainst, Does.Contain(EventLogIndexName).And.Contain("waits"), "RavenDB keeps indexing while ServiceControl is stopped, so a stale index only delays the background copy");
        }
        finally
        {
            await DocumentStore.Maintenance.SendAsync(new StartIndexingOperation(), TestContext.CurrentContext.CancellationToken);
        }
    }

    static IMigrationStartupCheck Check(IMigrationSource source) =>
        source.ContributedChecks(MigrationCategoryKind.Required).Single(check => check.Name == "RavenDB indexes the background copy reads are usable");
}
