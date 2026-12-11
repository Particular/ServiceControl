namespace ServiceControl.TimeoutManagement;

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ServiceControl.TimeoutManagement.Persistence;

public static class TimeoutManagementServiceCollectionExtensions
{
    /// <summary>
    /// Adds the timeout component to a host: its storage, API parts and background work. The primary and the
    /// <c>--timeout-management-only</c> host both call this, and nothing else in the component depends on which
    /// of them it runs in.
    /// </summary>
    public static void AddTimeoutManagement(this IHostApplicationBuilder hostBuilder, TimeoutManagementSettings settings, ITimeoutManagementPersistence persistence)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(persistence);

        var services = hostBuilder.Services;

        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IFailedTimeoutLookup, NoFailedTimeoutLookup>();

        persistence.AddPersistence(services);
    }

    /// <summary>Adds what setup needs: the storage installer. The queue is provisioned by the host.</summary>
    public static void AddTimeoutManagementInstaller(this IHostApplicationBuilder hostBuilder, TimeoutManagementSettings settings, ITimeoutManagementPersistence persistence)
    {
        hostBuilder.Services.AddSingleton(settings);
        persistence.AddInstaller(hostBuilder.Services);
    }
}
