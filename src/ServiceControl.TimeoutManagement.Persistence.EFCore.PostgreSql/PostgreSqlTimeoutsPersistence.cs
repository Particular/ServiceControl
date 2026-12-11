namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using ServiceControl.TimeoutManagement.Persistence;

public sealed class PostgreSqlTimeoutManagementPersistenceConfiguration : ITimeoutManagementPersistenceConfiguration
{
    public string DefaultSchema => "timeouts";

    public ITimeoutManagementPersistence Create(TimeoutManagementStorageSettings settings) => new PostgreSqlTimeoutsPersistence(settings);
}

public sealed class PostgreSqlTimeoutsPersistence(TimeoutManagementStorageSettings settings) : TimeoutsPersistence<PostgreSqlTimeoutsDbContext>(settings)
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options, TimeoutManagementStorageSettings storage, string schema)
    {
        options.UseNpgsql(storage.ConnectionString, npgsql =>
        {
            npgsql.CommandTimeout(storage.CommandTimeoutSeconds);
            npgsql.MigrationsHistoryTable(TimeoutsDbContext.MigrationsHistoryTableName, schema);
            npgsql.EnableRetryOnFailure();
        });

        options.ReplaceService<IMigrationsSqlGenerator, SchemaStampingNpgsqlMigrationsSqlGenerator>();
    }

    protected override TimeoutsSqlDialect CreateDialect(string schema) => new PostgreSqlTimeoutsDialect(schema);
}
