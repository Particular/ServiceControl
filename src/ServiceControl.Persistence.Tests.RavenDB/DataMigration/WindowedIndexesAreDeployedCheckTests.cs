namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Threading.Tasks;
using NUnit.Framework;
using Raven.Client.Documents.Operations.Indexes;
using ServiceControl.Configuration;
using ServiceControl.Persistence.RavenDB;
using ServiceControl.Persistence.RavenDB.DataMigration;
using ServiceControl.Persistence.RavenDB.DataMigration.Readers;

[TestFixture]
class WindowedIndexesAreDeployedCheckTests : RavenMigrationSourceTestBase
{
    static readonly string EventLogIndexName = new EventLogItems_ByRaisedAt().IndexName;

    string DatabaseName => ((RavenPersisterSettings)PersistenceSettings).DatabaseName;

    [Test]
    public async Task Refuses_a_missing_index_naming_it_and_the_remedy()
    {
        await DocumentStore.Maintenance.SendAsync(new DeleteIndexOperation(EventLogIndexName), TestContext.CurrentContext.CancellationToken);
        await using var lifecycle = await OpenLifecycle();
        var check = new WindowedIndexesAreDeployedCheck(lifecycle, [new EventLogReader(lifecycle)]);

        var refusal = Assert.ThrowsAsync<InvalidOperationException>(() => check.Run(TestContext.CurrentContext.CancellationToken));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(check.Name, Is.EqualTo("the indexes the background copy walks are deployed"));
            Assert.That(refusal.Message, Does.Contain(EventLogIndexName).And.Contain(DatabaseName).And.Contain("step 1 of the migration instructions"),
                "a database last run by an older version lacks the index, and the operator has to hear it before ServiceControl opens on SQL");
        }
    }

    async Task<RavenReadOnlySourceLifecycle> OpenLifecycle()
    {
        var lifecycle = new RavenReadOnlySourceLifecycle((RavenPersisterSettings)PersistenceSettings, new SettingsRootNamespace("ServiceControl"));
        await lifecycle.Open(TestContext.CurrentContext.CancellationToken);
        return lifecycle;
    }
}
