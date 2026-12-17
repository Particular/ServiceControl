namespace ServiceControl.TimeoutManagement;

using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Infrastructure;
using ServiceControl.Persistence;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// What the host decided about the timeout component: its settings, and the storage it runs on when it can run at all.
/// The decision is made once per <see cref="Settings"/> because setup, configuration and the commands all ask for it.
/// </summary>
sealed class TimeoutManagementRuntime
{
    TimeoutManagementRuntime(TimeoutManagementSettings settings, ITimeoutManagementPersistence persistence, string inactiveReason)
    {
        TimeoutSettings = settings;
        Persistence = persistence;
        InactiveReason = inactiveReason;
    }

    public TimeoutManagementSettings TimeoutSettings { get; }

    public ITimeoutManagementPersistence Persistence { get; }

    public string InactiveReason { get; }

    public string Schema { get; private init; }

    public bool IsActive => Persistence is not null;

    public static TimeoutManagementRuntime For(Settings settings) => cache.GetValue(settings, Create);

    static TimeoutManagementRuntime Create(Settings settings)
    {
        var timeoutSettings = TimeoutManagementSettings.Read(ServiceBus.Management.Infrastructure.Settings.Settings.SettingsRootNamespace, settings.InstanceName, settings.ValidateConfiguration);

        if (settings.TimeoutManagementCustomization is { } customize)
        {
            timeoutSettings = customize(timeoutSettings);
        }

        // The dedicated host exists to run the component, so the Enabled setting that switches it off in the primary does not apply.
        if (!timeoutSettings.Enabled && !settings.TimeoutManagementOnly)
        {
            return Inactive(timeoutSettings, "TimeoutManagement/Enabled is false");
        }

        var manifest = settings.StorageType is null ? null : PersistenceManifestLibrary.Find(settings.StorageType);

        if (manifest?.TimeoutManagementTypeName is null)
        {
            return Inactive(timeoutSettings, $"the '{settings.StorageType}' storage type cannot store timeouts yet");
        }

        try
        {
            var assemblyPath = Path.Combine(manifest.Location!, $"{manifest.AssemblyName}.dll");
            var loadContext = settings.AssemblyLoadContextResolver(assemblyPath);
            var type = Type.GetType(manifest.TimeoutManagementTypeName, loadContext.LoadFromAssemblyName, null, true)!;
            var configuration = (ITimeoutManagementPersistenceConfiguration)Activator.CreateInstance(type)!;

            var storage = timeoutSettings.ToStorageSettings(settings.PersisterSpecificSettings?.RelationalConnectionString);
            var schema = storage.Schema ?? configuration.DefaultSchema;
            storage = new TimeoutManagementStorageSettings
            {
                ConnectionString = storage.ConnectionString,
                Schema = schema,
                CommandTimeoutSeconds = storage.CommandTimeoutSeconds
            };

            return new TimeoutManagementRuntime(timeoutSettings, configuration.Create(storage), null) { Schema = schema };
        }
        catch (Exception e)
        {
            throw new Exception($"Could not load the timeout management persistence of the {settings.StorageType} storage type.", e);
        }
    }

    /// <summary>
    /// Whether setup has created the schema and the queue. A host that starts without it leaves the component inactive and creates nothing,
    /// as the other components create nothing outside setup. The answer is read once, when the host is built.
    /// </summary>
    public bool IsReady(ILogger logger)
    {
        if (!IsActive)
        {
            return false;
        }

        if (ready is null)
        {
            try
            {
                ready = Task.Run(() => Persistence.IsSetupComplete()).GetAwaiter().GetResult();

                if (!ready.Value)
                {
                    NotReadyReason = $"setup has not created the schema '{Schema}' and the queue '{TimeoutSettings.Queue}'. Run --setup with a login that may create them, or set TimeoutManagement/Enabled to false";
                }
            }
            catch (Exception e)
            {
                ready = false;
                NotReadyReason = $"the schema '{Schema}' cannot be read: {e.Message}";
            }

            if (!ready.Value)
            {
                logger.LogWarning("Timeout management is inactive: {Reason}. No timeout queue is advertised and /api/timeouts is not served. The error component is not affected", NotReadyReason);
            }
        }

        return ready.Value;
    }

    public string NotReadyReason { get; private set; }

    bool? ready;

    static TimeoutManagementRuntime Inactive(TimeoutManagementSettings timeoutSettings, string reason) => new(timeoutSettings, null, reason);

    /// <summary>Throws when the dedicated host cannot run, because that host has nothing else to do.</summary>
    public void RequireActiveForDedicatedHost()
    {
        if (!IsActive)
        {
            throw new Exception($"--timeout-management-only cannot run: {InactiveReason}. Timeout management needs SQL Server or PostgreSQL storage.");
        }
    }

    public void LogInactive(ILogger logger)
    {
        if (!IsActive)
        {
            logger.LogInformation("Timeout management is inactive: {Reason}. No timeout queue is advertised and /api/timeouts is not served, so ServicePulse cannot use timeout management through this instance. Dedicated --timeout-management-only hosts do not replace it", InactiveReason);
        }
    }

#pragma warning disable IDE0028 // The table is not a collection to initialize
    static readonly ConditionalWeakTable<Settings, TimeoutManagementRuntime> cache = new();
#pragma warning restore IDE0028
}
