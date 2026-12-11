namespace ServiceControl.TimeoutManagement.Persistence.EFCore;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Carries the configured schema to the context, the model cache and the migrations generator.</summary>
public sealed class TimeoutsSchemaOptionsExtension(string schema) : IDbContextOptionsExtension
{
    public string Schema { get; } = schema;

    public DbContextOptionsExtensionInfo Info => field ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services)
    {
    }

    public void Validate(IDbContextOptions options)
    {
    }

    sealed class ExtensionInfo(TimeoutsSchemaOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => $"using schema {Extension.Schema} ";

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
            debugInfo["ServiceControl.Timeouts:" + nameof(Schema)] = Extension.Schema;

        // Every schema shares one internal service provider, because the services that read the schema are scoped and reach it through IDbContextOptions.
        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        new TimeoutsSchemaOptionsExtension Extension => (TimeoutsSchemaOptionsExtension)base.Extension;
    }
}

public sealed class TimeoutsModelCacheKeyFactory : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory
{
    public object Create(Microsoft.EntityFrameworkCore.DbContext context, bool designTime) =>
        (context.GetType(), (context as TimeoutsDbContext)?.Schema, designTime);
}
