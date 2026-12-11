namespace ServiceControl.TimeoutManagement.Persistence.EFCore;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ServiceControl.Infrastructure.StartupChecks;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// The registration shared by the relational providers. A provider says how to configure its database and how to build its SQL
/// dialect, and the stores, the migrator and the startup check follow.
/// </summary>
public abstract partial class TimeoutsPersistence<TContext>(TimeoutManagementStorageSettings settings) : ITimeoutManagementPersistence
    where TContext : TimeoutsDbContext
{
    /// <summary>The schema. The host passes the configured one or the persister default.</summary>
    protected string Schema { get; } = ValidateSchema(settings.Schema);

    // The schema reaches DDL and statements as an identifier, so it is limited to the characters of a plain identifier.
    static string ValidateSchema(string? schema) =>
        schema is { Length: > 0 and <= 63 } && SchemaPattern().IsMatch(schema)
            ? schema
            : throw new ArgumentException($"The timeout storage schema '{schema}' is not valid. Use letters, digits and underscores, starting with a letter or underscore, up to 63 characters.", nameof(settings));

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial System.Text.RegularExpressions.Regex SchemaPattern();

    protected abstract void ConfigureProvider(DbContextOptionsBuilder options, TimeoutManagementStorageSettings settings, string schema);

    protected abstract TimeoutsSqlDialect CreateDialect(string schema);

    public void AddPersistence(IServiceCollection services)
    {
        AddContext(services);

        services.AddSingleton(_ => CreateDialect(Schema));
        services.AddSingleton<EfTimeoutManagementStore>();
        services.AddSingleton<ITimeoutManagementStore>(p => p.GetRequiredService<EfTimeoutManagementStore>());
        services.AddSingleton<IParkedMessageStore>(p => p.GetRequiredService<EfTimeoutManagementStore>());
        services.AddSingleton<ITimeoutMaintenanceStore>(p => p.GetRequiredService<EfTimeoutManagementStore>());

        services.AddSingleton<ITimeoutManagementDatabaseMigrator, TimeoutsDatabaseMigrator>();
        services.AddScoped<IStartupCheck, PendingTimeoutMigrationsStartupCheck>();
    }

    public void AddInstaller(IServiceCollection services)
    {
        AddContext(services);
        services.AddScoped<ITimeoutManagementDatabaseMigrator, TimeoutsDatabaseMigrator>();
    }

    void AddContext(IServiceCollection services)
    {
        services.AddDbContextFactory<TContext>(options =>
        {
            var schema = Schema;
            ConfigureProvider(options, settings, schema);

            ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(new TimeoutsSchemaOptionsExtension(schema));
            options.ReplaceService<IModelCacheKeyFactory, TimeoutsModelCacheKeyFactory>();

            // The stamped schema differs from the schema-less snapshot on purpose. The model tests check drift against the snapshot.
            options.ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning));
        });

        services.AddSingleton<ITimeoutsDbContextFactory, ContextFactory>();
    }

    sealed class ContextFactory(IDbContextFactory<TContext> factory) : ITimeoutsDbContextFactory
    {
        public TimeoutsDbContext Create() => factory.CreateDbContext();
    }

    sealed class TimeoutsDatabaseMigrator(ITimeoutsDbContextFactory factory) : ITimeoutManagementDatabaseMigrator
    {
        public async Task ApplyMigrations(CancellationToken cancellationToken = default)
        {
            await using var db = factory.Create();
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(40));
            await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> HasPendingMigrations(CancellationToken cancellationToken = default)
        {
            await using var db = factory.Create();
            return (await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any();
        }
    }

    sealed class PendingTimeoutMigrationsStartupCheck(ITimeoutManagementDatabaseMigrator migrator) : IStartupCheck
    {
        public async Task Check(CancellationToken cancellationToken = default)
        {
            if (await migrator.HasPendingMigrations(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The timeout management schema has pending migrations. Run the instance with --setup to apply them.");
            }
        }
    }
}
