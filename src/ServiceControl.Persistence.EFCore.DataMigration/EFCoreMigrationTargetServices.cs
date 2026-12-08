namespace ServiceControl.Persistence.EFCore.DataMigration;

using Microsoft.Extensions.DependencyInjection;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// What every EF Core migration target registers. A provider's entry point adds its own <see cref="Infrastructure.IMigrationSqlDialect"/> first.
/// </summary>
public static class EFCoreMigrationTargetServices
{
    public static void Add(IServiceCollection services)
    {
        services.AddSingleton<IMigrationTargetReadiness, EFCoreMigrationTargetReadiness>();
        services.AddSingleton<IMigrationTarget, EFCoreMigrationTarget>();
    }
}
