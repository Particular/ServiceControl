namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ServiceControl.TimeoutManagement.Persistence;

sealed partial class StoreHarness
{
    static async Task<StoreHarness> Create(ITimeoutManagementPersistence persistence, string connectionString, string schema, Func<Task> drop)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        persistence.AddPersistence(services);
        var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<ITimeoutManagementDatabaseMigrator>().ApplyMigrations();

        return new StoreHarness(provider, async () =>
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("ServiceControl_TESTS_SKIP_SCHEMA_CLEANUP"), "true", StringComparison.OrdinalIgnoreCase))
            {
                await drop();
            }
        })
        { Schema = schema, ConnectionString = connectionString };
    }
}