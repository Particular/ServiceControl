namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

sealed partial class StoreHarness
{
    public static async Task<StoreHarness> SqlServer(string schema = null)
    {
        var connectionString = await TestDatabases.SqlServer();
        schema ??= $"sc_tm_{Guid.NewGuid():n}";
        var settings = new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = schema };
        return await Create(new SqlServerTimeoutManagementPersistenceConfiguration().Create(settings), connectionString, schema, () => TestDatabases.DropSqlServerSchema(connectionString, schema));
    }
}