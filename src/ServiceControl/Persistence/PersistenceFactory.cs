namespace ServiceControl.Persistence
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.Loader;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.DependencyInjection;
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Persistence.DataMigration;

    static class PersistenceFactory
    {
        /// <summary>
        /// The manifest names of the two persisters built on EF Core. Anything that is true of both of them and
        /// of neither RavenDB nor a future persister is decided by this list.
        /// </summary>
        public static readonly string[] SqlPersistenceNames = ["SQLServer", "PostgreSQL"];

        public static IPersistence Create(Settings settings, bool maintenanceMode = false)
        {
            var persistenceConfiguration = CreatePersistenceConfiguration(settings.StorageType, settings);

            if (maintenanceMode && !persistenceConfiguration.SupportsMaintenanceMode)
            {
                throw new Exception($"Maintenance mode is not supported by the {settings.StorageType} storage type. It is only available on RavenDB, where it starts the embedded database so RavenDB Studio can be used.");
            }

            //HINT: This is false when executed from acceptance tests
            settings.PersisterSpecificSettings ??= persistenceConfiguration.CreateSettings(Settings.SettingsRootNamespace);
            settings.PersisterSpecificSettings.MaintenanceMode = maintenanceMode;
            settings.PersisterSpecificSettings.RunRetentionSweep = !settings.ErrorIngestionOnly;

            var persistence = persistenceConfiguration.Create(settings.PersisterSpecificSettings);
            return persistence;
        }

        /// <summary>
        /// The persistence a migration copies from. RavenDB is the only source supported today.
        /// </summary>
        public const string MigrationSourcePersistenceType = "RavenDB";

        public static IMigrationSource CreateMigrationSource(Settings settings)
        {
            var manifest = FindManifest(MigrationSourcePersistenceType);
            var loadContext = settings.AssemblyLoadContextResolver(PersisterAssemblyPath(manifest));
            var sourceFactory = (IMigrationSourceFactory)CreateMigrationEntryPoint(manifest, manifest.MigrationSourceTypeName, loadContext);

            return sourceFactory.CreateSource(Settings.SettingsRootNamespace);
        }

        /// <summary>
        /// Adds the services of the target persister's migration library, which loads into the load context of the persister that was just registered.
        /// </summary>
        public static void AddMigrationTarget(Settings settings, IServiceCollection services)
        {
            var manifest = FindManifest(settings.StorageType);

            if (manifest.MigrationTargetTypeName is null)
            {
                return;
            }

            var loadContext = AssemblyLoadContext.GetLoadContext(settings.PersisterSpecificSettings.GetType().Assembly);
            ((IMigrationTargetRegistration)CreateMigrationEntryPoint(manifest, manifest.MigrationTargetTypeName, loadContext)).AddMigrationTarget(services);
        }

        public static async Task<IMigrationSource> OpenMigrationSource(Settings settings, CancellationToken cancellationToken = default)
        {
            var source = CreateMigrationSource(settings);
            var opened = false;

            try
            {
                await source.Open(cancellationToken);
                opened = true;
            }
            finally
            {
                if (!opened)
                {
                    await source.DisposeAsync();
                }
            }

            return source;
        }

        static PersistenceManifest FindManifest(string persistenceType)
        {
            var persistenceManifest = PersistenceManifestLibrary.Find(persistenceType)
                ?? throw new Exception($"There is no persistence named '{persistenceType}'. Available: {string.Join(", ", PersistenceManifestLibrary.PersistenceManifests.Where(m => m.IsSupported).Select(m => m.Name))}.");

            if (persistenceManifest.TypeName is null)
            {
                throw new Exception($"The '{persistenceManifest.DisplayName}' persistence no longer ships an assembly and cannot be loaded.");
            }

            return persistenceManifest;
        }

        static string PersisterAssemblyPath(PersistenceManifest manifest) => Path.Combine(manifest.Location, $"{manifest.AssemblyName}.dll");

        // The migration library is not in the persister's deps.json, so it and the shared libraries it needs are loaded from the persister folder.
        static object CreateMigrationEntryPoint(PersistenceManifest manifest, string typeName, AssemblyLoadContext loadContext)
        {
            var assemblyName = manifest.MigrationAssemblyName
                ?? throw new Exception($"The '{manifest.DisplayName}' persistence ships no migration library.");

            try
            {
                Assembly assembly;

                if (loadContext == AssemblyLoadContext.Default)
                {
                    // A host that references the library, as the acceptance tests do, has it and its dependencies in the default context already.
                    assembly = loadContext.LoadFromAssemblyName(new AssemblyName(assemblyName));
                }
                else
                {
                    loadContext.Resolving += (context, name) =>
                    {
                        var path = Path.Combine(manifest.Location, $"{name.Name}.dll");
                        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
                    };

                    assembly = loadContext.LoadFromAssemblyPath(Path.Combine(manifest.Location, $"{assemblyName}.dll"));
                }

                return Activator.CreateInstance(Type.GetType(typeName, _ => assembly, null, true));
            }
            catch (Exception e)
            {
                throw new Exception($"Could not load the migration library {assemblyName} of the {manifest.DisplayName} persistence.", e);
            }
        }

        static IPersistenceConfiguration CreatePersistenceConfiguration(string persistenceType, Settings settings)
        {
            var persistenceManifest = FindManifest(persistenceType);

            try
            {
                var loadContext = settings.AssemblyLoadContextResolver(PersisterAssemblyPath(persistenceManifest));
                var customizationType = Type.GetType(persistenceManifest.TypeName, loadContext.LoadFromAssemblyName, null, true);

                return (IPersistenceConfiguration)Activator.CreateInstance(customizationType);
            }
            catch (Exception e)
            {
                throw new Exception($"Could not load persistence customization type {persistenceType}.", e);
            }
        }
    }
}