namespace ServiceControl.Persistence.DataMigration;

using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The entry point of a storage-specific migration library that writes a migration's rows.
/// The host loads it into the persister's own load context, which is the one the persister's types live in.
/// </summary>
public interface IMigrationTargetRegistration
{
    /// <summary>Adds the target's services next to the ones the persister registered.</summary>
    void AddMigrationTarget(IServiceCollection services);
}
