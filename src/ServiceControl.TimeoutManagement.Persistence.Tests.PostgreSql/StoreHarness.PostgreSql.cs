namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

sealed partial class StoreHarness
{
    public static async Task<StoreHarness> PostgreSql(string schema = null)
    {
        var connectionString = await TestDatabases.PostgreSql();
        schema ??= $"sc_tm_{Guid.NewGuid():n}";
        var settings = new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = schema };
        return await Create(new PostgreSqlTimeoutManagementPersistenceConfiguration().Create(settings), connectionString, schema, () => TestDatabases.DropPostgreSqlSchema(connectionString, schema));
    }
}