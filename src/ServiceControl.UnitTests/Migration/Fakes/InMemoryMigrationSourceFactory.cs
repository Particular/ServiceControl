#nullable enable
namespace ServiceControl.UnitTests.Migration.Fakes;

using ServiceControl.Configuration;
using ServiceControl.Persistence.DataMigration;

public sealed class InMemoryMigrationSourceFactory(IMigrationSource source) : IMigrationSourceFactory
{
    public int Created { get; private set; }

    public IMigrationSource CreateSource(SettingsRootNamespace settingsRoot)
    {
        Created++;
        return source;
    }
}
