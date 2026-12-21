using System.Text.Json;
using NServiceBus;

namespace TestingTool.SagaTimeouts;

/// <summary>
/// The dedicated endpoint that hosts the saga timeouts scenario. It starts the first time the scenario starts and runs until
/// the tool shuts down, so the receiver stays live for timeouts that fire or that an operator changes after the scenario stopped.
/// </summary>
public interface ISagaTimeoutsEndpoint
{
    /// <summary>
    /// Checks the setup and starts the endpoint if it is not running. Returns the setup error to show the user, or null when
    /// the endpoint is ready.
    /// </summary>
    Task<string?> EnsureStartedAsync(CancellationToken ct);

    /// <summary>The session of the running endpoint. Only valid after <see cref="EnsureStartedAsync"/> returned null.</summary>
    IMessageSession Session { get; }
}

/// <summary>Stands in for the endpoint in a build that does not reference the saga timeout packages.</summary>
public sealed class UnavailableSagaTimeoutsEndpoint : ISagaTimeoutsEndpoint
{
    public Task<string?> EnsureStartedAsync(CancellationToken ct) => Task.FromResult<string?>(
        "This build of the testing tool does not include saga timeouts. Build it with -p:SagaTimeoutsFeaturePackages=true " +
        "and the saga timeout packages in a local feed. The testing tool README describes the steps.");

    public IMessageSession Session => throw new InvalidOperationException("The saga timeouts endpoint is not available in this build.");
}

public static class SagaTimeoutsSetup
{
    public const string ConnectionStringName = "sagatimeouts";
    public const string TimeoutManagementQueueKey = "TimeoutManagementQueue";

    /// <summary>
    /// Reads the timeout management queue from the connection details document of ServiceControl, in the shape that
    /// <c>/api/connection</c> serves and Core reads: the string entries of its <c>settings</c> object, or of the root.
    /// Returns null when the entry is missing or the text is not a JSON object.
    /// </summary>
    public static string? FindTimeoutManagementQueue(string connectionDetailsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(connectionDetailsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object)
            {
                root = settings;
            }

            return root.TryGetProperty(TimeoutManagementQueueKey, out var queue) && queue.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(queue.GetString())
                ? queue.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string MissingConnectionStringError() =>
        $"Saga timeouts need a SQL Server database of their own, separate from the ServiceControl database. Set the '{ConnectionStringName}' connection string (ConnectionStrings__{ConnectionStringName}). " +
        "The Aspire AppHost sets it when it runs with --storage SqlServer.";

    public static string MissingTimeoutManagementError(string serviceControlUrl) =>
        $"ServiceControl at {serviceControlUrl} does not advertise a TimeoutManagementQueue in /api/connection, so its timeout management component is not active. " +
        "The primary needs SQL Server or PostgreSQL storage, a finished --setup that created the timeouts schema and queue, a restart after that setup, and TimeoutManagement/Enabled not set to false.";
}

public static class SagaTimeoutsServiceCollectionExtensions
{
    /// <summary>Registers the real endpoint when the saga timeout packages are referenced, otherwise a stand-in that explains how to enable it.</summary>
    public static IServiceCollection AddSagaTimeoutsEndpoint(this IServiceCollection services)
    {
#if SAGA_TIMEOUTS_FEATURE
        services.AddSingleton<SagaTimeoutsEndpoint>();
        services.AddSingleton<ISagaTimeoutsEndpoint>(sp => sp.GetRequiredService<SagaTimeoutsEndpoint>());
        services.AddHostedService(sp => sp.GetRequiredService<SagaTimeoutsEndpoint>());
#else
        services.AddSingleton<ISagaTimeoutsEndpoint, UnavailableSagaTimeoutsEndpoint>();
#endif
        return services;
    }
}
