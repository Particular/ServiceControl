namespace ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.SqlServer.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Update;

/// <summary>Points the scaffolded migrations at the configured schema as they are turned into SQL.</summary>
sealed class SchemaStampingSqlServerMigrationsSqlGenerator(
    MigrationsSqlGeneratorDependencies dependencies,
    ICommandBatchPreparer commandBatchPreparer,
    IDbContextOptions contextOptions)
    : SqlServerMigrationsSqlGenerator(dependencies, commandBatchPreparer)
{
    readonly string? schema = contextOptions.FindExtension<TimeoutsSchemaOptionsExtension>()?.Schema;

    public override IReadOnlyList<MigrationCommand> Generate(IReadOnlyList<MigrationOperation> operations, IModel? model = null, MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default)
    {
        if (schema is null)
        {
            return base.Generate(operations, model, options);
        }

        MigrationOperation[] stamped = [.. operations.Select(o => MigrationSchemaStamper.Stamp(o, schema, name => $"[{name}]"))];
        return base.Generate(stamped, model, options);
    }
}
