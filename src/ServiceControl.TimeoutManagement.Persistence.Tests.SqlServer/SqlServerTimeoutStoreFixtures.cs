namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

[TestFixture]
[Category("SqlServer")]
class SqlServerTimeoutStoreTests : TimeoutStoreContractTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.SqlServer();
}

[TestFixture]
[Category("SqlServer")]
class SqlServerInterleavingTests : InterleavingTests
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.SqlServer();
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
class SqlServerIngestionBenchmark : IngestionBenchmark
{
    protected override Task<StoreHarness> CreateHarness() => StoreHarness.SqlServer();
}