namespace ServiceControl.TimeoutManagement;

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NServiceBus.CustomChecks;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Retention;

public static class TimeoutManagementServiceCollectionExtensions
{
    internal const string ReadyTag = "ready";

    /// <summary>
    /// Adds the timeout component to a host: its storage, API parts and background work. The primary and the
    /// <c>--timeout-management-only</c> host both call this.
    /// </summary>
    /// <param name="hostBuilder">The host to add the component to.</param>
    /// <param name="settings">The settings of the component.</param>
    /// <param name="persistence">The storage of the component.</param>
    /// <param name="isDedicatedHost">
    /// Whether the host exists to run the component, as <c>--timeout-management-only</c> does. Only then does a failing receiver make
    /// the host unready. The component is optional in the primary, so a fault of it must not take the primary out of rotation.
    /// </param>
    public static void AddTimeoutManagement(this IHostApplicationBuilder hostBuilder, TimeoutManagementSettings settings, ITimeoutManagementPersistence persistence, bool isDedicatedHost = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(persistence);

        var services = hostBuilder.Services;

        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IFailedTimeoutLookup, NoFailedTimeoutLookup>();

        persistence.AddPersistence(services);

        services.AddSingleton<TimeoutIngestionState>();
        services.AddSingleton<TimeoutBatchProcessor>();
        services.AddSingleton<Commands.TimeoutCommandService>();

        // The host starts hosted services in registration order: parked messages are replayed before the receiver starts.
        services.AddHostedService<ParkedMessageReplayService>();
        services.AddHostedService<TimeoutIngestion>();
        services.AddHostedService<TimeoutRetentionService>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICustomCheck, ParkedMessagesCustomCheck>());

        // The tag is the one ServiceControl's readiness endpoint selects. Without it the check is still registered, but only
        // a dedicated host answers readiness for the component.
        services.AddHealthChecks().AddCheck<TimeoutManagementHealthCheck>("timeout-ingestion", tags: isDedicatedHost ? [ReadyTag] : []);
    }

    /// <summary>Adds what setup needs: the storage installer. The queue is provisioned by the host.</summary>
    public static void AddTimeoutManagementInstaller(this IHostApplicationBuilder hostBuilder, TimeoutManagementSettings settings, ITimeoutManagementPersistence persistence)
    {
        hostBuilder.Services.AddSingleton(settings);
        persistence.AddInstaller(hostBuilder.Services);
    }
}
