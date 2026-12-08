namespace ServiceControl.Persistence.EFCore.PostgreSql.DataMigration;

using Microsoft.Extensions.DependencyInjection;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.DataMigration;
using ServiceControl.Persistence.EFCore.Infrastructure;

/// <summary>
/// The entry point named by the PostgreSQL persistence manifest.
/// </summary>
class PostgreSqlMigrationTargetRegistration : IMigrationTargetRegistration
{
    public void AddMigrationTarget(IServiceCollection services)
    {
        services.AddSingleton<IMigrationSqlDialect, PostgreSqlMigrationSqlDialect>();
        EFCoreMigrationTargetServices.Add(services);
    }
}
