namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>A host that starts before setup must find the component not set up, and must not create the schema to find out.</summary>
abstract class SetupMarkerTests
{
    protected abstract Task<(ITimeoutManagementPersistence Persistence, string Schema, string ConnectionString)> Create();
    protected abstract Task<bool> SchemaExists(string connectionString, string schema);
    protected abstract Task Drop(string connectionString, string schema);

    [Test]
    public async Task Setup_is_incomplete_until_the_migrations_and_the_marker_exist_and_checking_creates_nothing()
    {
        var (persistence, schema, connectionString) = await Create();
        try
        {
            Assert.That(await persistence.IsSetupComplete(), Is.False, "no schema");
            Assert.That(await SchemaExists(connectionString, schema), Is.False, "the check did not create the schema");

            var services = new ServiceCollection();
            persistence.AddInstaller(services);
            await using var provider = services.BuildServiceProvider();
            var migrator = provider.GetRequiredService<ITimeoutManagementDatabaseMigrator>();

            await migrator.ApplyMigrations();
            Assert.That(await persistence.IsSetupComplete(), Is.False, "migrated, but setup did not finish");

            await migrator.MarkSetupComplete();
            await migrator.MarkSetupComplete();
            Assert.That(await persistence.IsSetupComplete(), Is.True);
        }
        finally
        {
            await Drop(connectionString, schema);
        }
    }
}
