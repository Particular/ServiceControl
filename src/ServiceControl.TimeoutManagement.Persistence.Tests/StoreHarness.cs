namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.InMemory;

/// <summary>One store on its own schema, so tests of any provider run side by side.</summary>
sealed partial class StoreHarness : IAsyncDisposable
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

    public async ValueTask DisposeAsync()
    {
        await provider.DisposeAsync();
        await cleanup();
    }
}
