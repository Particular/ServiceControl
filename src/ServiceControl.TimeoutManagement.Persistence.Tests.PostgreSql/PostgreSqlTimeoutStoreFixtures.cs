namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using Npgsql;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

[TestFixture]
[Category("PostgreSql")]
class PostgreSqlTimeoutStoreTests : TimeoutStoreContractTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.PostgreSql();
}

[TestFixture]
[Category("PostgreSql")]
class PostgreSqlInterleavingTests : InterleavingTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.PostgreSql();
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

[TestFixture]
class PostgreSqlIngestionBenchmark : IngestionBenchmark
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.PostgreSql();
}