namespace ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using ServiceControl.TimeoutManagement.Persistence;

public sealed class SqlServerTimeoutManagementPersistenceConfiguration : ITimeoutManagementPersistenceConfiguration
{
    public string DefaultSchema => "timeouts";

    public ITimeoutManagementPersistence Create(TimeoutManagementStorageSettings settings) => new SqlServerTimeoutsPersistence(settings);
}

public sealed class SqlServerTimeoutsPersistence(TimeoutManagementStorageSettings settings) : TimeoutsPersistence<SqlServerTimeoutsDbContext>(settings)
{
    protected override void ConfigureProvider(IServiceProvider services, DbContextOptionsBuilder options, TimeoutManagementStorageSettings storage, string schema)
    {
        options.UseSqlServer(storage.ConnectionString, sql =>
        {
            sql.CommandTimeout(storage.CommandTimeoutSeconds);
            sql.MigrationsHistoryTable(TimeoutsDbContext.MigrationsHistoryTableName, schema);
            sql.EnableRetryOnFailure();
        });

        options.ReplaceService<IMigrationsSqlGenerator, SchemaStampingSqlServerMigrationsSqlGenerator>();
    }

    protected override TimeoutsSqlDialect CreateDialect(string schema) => new SqlServerTimeoutsDialect(schema);
}
