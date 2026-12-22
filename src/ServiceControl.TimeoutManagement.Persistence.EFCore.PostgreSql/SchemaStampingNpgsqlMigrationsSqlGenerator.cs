namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations;

/// <summary>Points the scaffolded migrations at the configured schema as they are turned into SQL.</summary>
// Npgsql's generator takes INpgsqlSingletonOptions, which it ships as an internal API, and there is no other way to derive from it.
#pragma warning disable EF1001 // Internal EF Core API usage
sealed class SchemaStampingNpgsqlMigrationsSqlGenerator(
    MigrationsSqlGeneratorDependencies dependencies,
    INpgsqlSingletonOptions npgsqlSingletonOptions,
    IDbContextOptions contextOptions)
    : NpgsqlMigrationsSqlGenerator(dependencies, npgsqlSingletonOptions)
{
    readonly string? schema = contextOptions.FindExtension<TimeoutsSchemaOptionsExtension>()?.Schema;

    public override IReadOnlyList<MigrationCommand> Generate(IReadOnlyList<MigrationOperation> operations, IModel? model = null, MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default)
    {
        if (schema is null)
        {
            return base.Generate(operations, model, options);
        }

        MigrationOperation[] stamped = [.. operations.Select(o => MigrationSchemaStamper.Stamp(o, schema, name => $"\"{name}\""))];
        return base.Generate(stamped, model, options);
    }
}
#pragma warning restore EF1001
