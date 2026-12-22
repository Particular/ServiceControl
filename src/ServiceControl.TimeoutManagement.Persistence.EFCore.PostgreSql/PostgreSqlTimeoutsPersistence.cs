namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using ServiceControl.PostgreSql.TokenAuthentication;
using ServiceControl.TimeoutManagement.Persistence;

public sealed class PostgreSqlTimeoutManagementPersistenceConfiguration : ITimeoutManagementPersistenceConfiguration
{
    public string DefaultSchema => "timeouts";

    public ITimeoutManagementPersistence Create(TimeoutManagementStorageSettings settings) => new PostgreSqlTimeoutsPersistence(settings);
}

public sealed class PostgreSqlTimeoutsPersistence : TimeoutsPersistence<PostgreSqlTimeoutsDbContext>
{
    const string ConnectionStringSetting = "TimeoutManagement/Database/ConnectionString or Database/ConnectionString";

    readonly PostgreSqlTokenAuthentication? tokenAuthentication;
    readonly string connectionString;

    public PostgreSqlTimeoutsPersistence(TimeoutManagementStorageSettings settings) : base(settings) =>
        tokenAuthentication = PostgreSqlTokenAuthentication.Parse(settings.ConnectionString, ConnectionStringSetting, out connectionString);

    protected override void AddProviderServices(IServiceCollection services)
    {
        if (tokenAuthentication is not { } authentication)
        {
            return;
        }

        services.TryAddSingleton(provider => authentication.CreateTokenProvider(TokenLogger(provider)));
        services.TryAddSingleton(provider => new TimeoutsDataSource(PostgreSqlTokenDataSource.Build(connectionString, provider.GetRequiredService<IPostgreSqlTokenProvider>())));
    }

    protected override void ConfigureProvider(IServiceProvider services, DbContextOptionsBuilder options, TimeoutManagementStorageSettings storage, string schema)
    {
        void Configure(NpgsqlDbContextOptionsBuilder npgsql)
        {
            npgsql.CommandTimeout(storage.CommandTimeoutSeconds);
            npgsql.MigrationsHistoryTable(TimeoutsDbContext.MigrationsHistoryTableName, schema);
            npgsql.EnableRetryOnFailure();
        }

        if (tokenAuthentication is null)
        {
            options.UseNpgsql(connectionString, Configure);
        }
        else
        {
            options.UseNpgsql(services.GetRequiredService<TimeoutsDataSource>().DataSource, Configure);
        }

        options.ReplaceService<IMigrationsSqlGenerator, SchemaStampingNpgsqlMigrationsSqlGenerator>();
    }

    protected override TimeoutsSqlDialect CreateDialect(string schema) => new PostgreSqlTimeoutsDialect(schema);

    // The setup check builds a container without logging.
    static ILogger TokenLogger(IServiceProvider provider) =>
        (provider.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger<PostgreSqlTimeoutsPersistence>();
}

/// <summary>
/// The timeout store's own data source. The primary registers an <see cref="NpgsqlDataSource"/> in the same container for its own
/// connection string, which can differ from the timeout store's.
/// </summary>
sealed class TimeoutsDataSource(NpgsqlDataSource dataSource) : IAsyncDisposable, IDisposable
{
    public NpgsqlDataSource DataSource { get; } = dataSource;

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();

    public void Dispose() => DataSource.Dispose();
}
