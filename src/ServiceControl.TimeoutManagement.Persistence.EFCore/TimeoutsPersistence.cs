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

    protected abstract void ConfigureProvider(IServiceProvider services, DbContextOptionsBuilder options, TimeoutManagementStorageSettings settings, string schema);

    /// <summary>Registers what <see cref="ConfigureProvider"/> resolves.</summary>
    protected virtual void AddProviderServices(IServiceCollection services)
    {
    }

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

    public async Task<bool> IsSetupComplete(CancellationToken cancellationToken = default)
    {
        // A host that starts without setup must find out without creating anything, so this reads through a context of its own.
        var services = new ServiceCollection();
        AddInstaller(services);
        var provider = services.BuildServiceProvider();
        await using (provider.ConfigureAwait(false))
        {
            var factory = provider.GetRequiredService<ITimeoutsDbContextFactory>();
            await using var db = factory.Create();

            if ((await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any())
            {
                return false;
            }

            return await db.ComponentState.AnyAsync(s => s.Key == SetupCompleteKey, cancellationToken).ConfigureAwait(false);
        }
    }

    internal const string SetupCompleteKey = "setup-completed";

    void AddContext(IServiceCollection services)
    {
        AddProviderServices(services);

        services.AddDbContextFactory<TContext>((provider, options) =>
        {
            var schema = Schema;
            ConfigureProvider(provider, options, settings, schema);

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

        public async Task MarkSetupComplete(CancellationToken cancellationToken = default)
        {
            await using var db = factory.Create();

            if (!await db.ComponentState.AnyAsync(s => s.Key == SetupCompleteKey, cancellationToken).ConfigureAwait(false))
            {
                db.ComponentState.Add(new ComponentStateEntity { Key = SetupCompleteKey, Value = 1 });

                try
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (DbUpdateException)
                {
                    // Two setups that finish together both write the marker, and one of them loses on the key. The marker exists either way.
                    if (!await db.ComponentState.AsNoTracking().AnyAsync(s => s.Key == SetupCompleteKey, cancellationToken).ConfigureAwait(false))
                    {
                        throw;
                    }
                }
            }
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
