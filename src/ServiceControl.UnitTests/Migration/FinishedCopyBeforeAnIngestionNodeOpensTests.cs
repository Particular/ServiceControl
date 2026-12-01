namespace ServiceControl.UnitTests.Migration;

using System;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Migration;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;

[TestFixture]
class FinishedCopyBeforeAnIngestionNodeOpensTests
{
    [Test]
    public async Task A_category_blocked_behind_a_failed_one_is_named_as_waiting_for_it()
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(new MigrationCheckpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.CompleteWithErrors, "cursor-33", 18, 15, null, null, null, null, null, null));
        await store.Upsert(new MigrationCheckpoint(MigrationCategoryIds.EndpointSettings, MigrationCategoryState.Blocked, null, 0, 0, null, null, null, null, null, null));

        var exception = Assert.ThrowsAsync<Exception>(() => new FinishedCopyBeforeAnIngestionNodeOpens(store, "ServiceControl").StartingAsync());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Does.Contain($"{MigrationCategoryIds.EndpointSettings} is waiting for {MigrationCategoryIds.KnownEndpoints} (Blocked)"));
            Assert.That(exception.Message, Does.Not.Contain($"{MigrationCategoryIds.EndpointSettings} is Copying"));
        }
    }

    [Test]
    public async Task An_unfinished_row_under_an_id_this_build_does_not_know_refuses_the_start()
    {
        var store = new InMemoryMigrationCheckpointStore();
        await store.Upsert(new MigrationCheckpoint("SomeCategoryFromANewerBuild", MigrationCategoryState.InProgress, "cursor-1", 3, 0, null, null, null, null, null, null));

        var exception = Assert.ThrowsAsync<Exception>(() => new FinishedCopyBeforeAnIngestionNodeOpens(store, "this error ingestion only host").StartingAsync());

        Assert.That(exception.Message, Does.Contain("SomeCategoryFromANewerBuild"), "a newer build may have written it for a category that must finish");
    }
}
