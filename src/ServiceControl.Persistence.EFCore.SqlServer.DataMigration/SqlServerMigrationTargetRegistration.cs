namespace ServiceControl.Persistence.EFCore.SqlServer.DataMigration;

using Microsoft.Extensions.DependencyInjection;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.DataMigration;
using ServiceControl.Persistence.EFCore.Infrastructure;

/// <summary>
/// The entry point named by the SQL Server persistence manifest.
/// </summary>
class SqlServerMigrationTargetRegistration : IMigrationTargetRegistration
{
    public void AddMigrationTarget(IServiceCollection services)
    {
        services.AddSingleton<IMigrationSqlDialect, SqlServerMigrationSqlDialect>();
        EFCoreMigrationTargetServices.Add(services);
    }
}
