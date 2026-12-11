namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;
using ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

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

[TestFixture]
[Category("SqlServer")]
class SqlServerSetupMarkerTests : SetupMarkerTests
{
    protected override async Task<(ITimeoutManagementPersistence, string, string)> Create()
    {
        var connectionString = await TestDatabases.SqlServer();
        var schema = $"sc_tm_{Guid.NewGuid():n}";
        return (new SqlServerTimeoutManagementPersistenceConfiguration().Create(new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = schema }), schema, connectionString);
    }

    protected override async Task<bool> SchemaExists(string connectionString, string schema)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT CASE WHEN SCHEMA_ID(@schema) IS NULL THEN 0 ELSE 1 END", connection);
        command.Parameters.AddWithValue("@schema", schema);
        return (int)await command.ExecuteScalarAsync() == 1;
    }

    protected override Task Drop(string connectionString, string schema) => TestDatabases.DropSqlServerSchema(connectionString, schema);
}

[TestFixture]
[Category("PostgreSql")]
class PostgreSqlSetupMarkerTests : SetupMarkerTests
{
    protected override async Task<(ITimeoutManagementPersistence, string, string)> Create()
    {
        var connectionString = await TestDatabases.PostgreSql();
        var schema = $"sc_tm_{Guid.NewGuid():n}";
        return (new PostgreSqlTimeoutManagementPersistenceConfiguration().Create(new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = schema }), schema, connectionString);
    }

    protected override async Task<bool> SchemaExists(string connectionString, string schema)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT 1 FROM pg_namespace WHERE nspname = @schema", connection);
        command.Parameters.AddWithValue("schema", schema);
        return await command.ExecuteScalarAsync() is not null;
    }

    protected override Task Drop(string connectionString, string schema) => TestDatabases.DropPostgreSqlSchema(connectionString, schema);
}
