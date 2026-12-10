namespace ServiceControl.Migration;

using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Configuration;
using ServiceControl.Persistence;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// The source the background copy and the status API create: the persister a migration copies from, loaded from its
/// manifest as the offline command loads it. Creating a source opens nothing.
/// </summary>
sealed class PersistenceMigrationSourceFactory(Settings settings) : IMigrationSourceFactory
{
    public IMigrationSource CreateSource(SettingsRootNamespace settingsRoot) => PersistenceFactory.CreateMigrationSource(settings, settingsRoot);
}
