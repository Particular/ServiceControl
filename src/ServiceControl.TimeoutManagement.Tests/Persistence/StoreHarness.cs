namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;
using ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;
using ServiceControl.TimeoutManagement.Persistence.InMemory;

/// <summary>One store on its own schema, so tests of any provider run side by side.</summary>
sealed class StoreHarness : IAsyncDisposable
{
    readonly ServiceProvider provider;
    readonly Func<Task> cleanup;

    StoreHarness(ServiceProvider provider, Func<Task> cleanup)
    {
        this.provider = provider;
        this.cleanup = cleanup;
    }

    public IServiceProvider Provider => provider;
    public ITimeoutManagementStore Store => provider.GetRequiredService<ITimeoutManagementStore>();
    public IParkedMessageStore Parked => provider.GetRequiredService<IParkedMessageStore>();
    public ITimeoutMaintenanceStore Maintenance => provider.GetRequiredService<ITimeoutMaintenanceStore>();
    public string Schema { get; private init; }
    public string ConnectionString { get; private init; }

    public static Task<StoreHarness> InMemory()
    {
        var store = new InMemoryTimeoutManagementStore();
        var services = new ServiceCollection();
        services.AddSingleton<ITimeoutManagementStore>(store);
        services.AddSingleton<IParkedMessageStore>(store);
        services.AddSingleton<ITimeoutMaintenanceStore>(store);
        return Task.FromResult(new StoreHarness(services.BuildServiceProvider(), () => Task.CompletedTask));
    }

    public static async Task<StoreHarness> SqlServer(string schema = null)
    {
        var connectionString = await TestDatabases.SqlServer();
        schema ??= $"sc_tm_{Guid.NewGuid():n}";
        var settings = new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = schema };
        return await Create(new SqlServerTimeoutManagementPersistenceConfiguration().Create(settings), connectionString, schema, () => TestDatabases.DropSqlServerSchema(connectionString, schema));
    }

    public static async Task<StoreHarness> PostgreSql(string schema = null)
    {
        var connectionString = await TestDatabases.PostgreSql();
        schema ??= $"sc_tm_{Guid.NewGuid():n}";
        var settings = new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = schema };
        return await Create(new PostgreSqlTimeoutManagementPersistenceConfiguration().Create(settings), connectionString, schema, () => TestDatabases.DropPostgreSqlSchema(connectionString, schema));
    }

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

    public async ValueTask DisposeAsync()
    {
        await provider.DisposeAsync();
        await cleanup();
    }
}
