namespace ServiceControl.Persistence.RavenDB.DataMigration;

using ServiceControl.Configuration;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// The entry point named by the RavenDB persistence manifest.
/// </summary>
class RavenMigrationSourceFactory : IMigrationSourceFactory
{
    public IMigrationSource CreateSource(SettingsRootNamespace settingsRoot) =>
        new RavenMigrationSource(new RavenReadOnlySourceLifecycle((RavenPersisterSettings)new RavenPersistenceConfiguration().CreateSettings(settingsRoot), settingsRoot));
}
