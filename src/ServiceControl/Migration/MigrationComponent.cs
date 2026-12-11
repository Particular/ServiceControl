namespace ServiceControl.Migration;

using EventLog;
using ExternalIntegrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Particular.ServiceControl;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Persistence.DataMigration;
using Transports;

class MigrationComponent : ServiceControlComponent
{
    public override void Configure(Settings settings, ITransportCustomization transportCustomization, IHostApplicationBuilder hostBuilder)
    {
        var services = hostBuilder.Services;

        services.AddSingleton<MigrationCopierCoordinator>();
        services.AddSingleton<IMigrationSourceFactory, PersistenceMigrationSourceFactory>();

        services.AddHostedService(provider => new MigrationBeforeTheHostOpens(provider));
        services.AddHostedService(provider => new RecordHostOpenedOnTarget(provider));
        services.AddSingleton<OptionalCategoryCopier>();
        services.AddHostedService(provider => provider.GetRequiredService<OptionalCategoryCopier>());

        services.AddEventLogMapping<MigrationCategoryStartedDefinition>();
        services.AddEventLogMapping<MigrationCategoryPausedDefinition>();
        services.AddEventLogMapping<MigrationCategoryResumedDefinition>();
        services.AddEventLogMapping<MigrationCategoryRetriedDefinition>();
        services.AddEventLogMapping<MigrationCategoryAbandonedDefinition>();
        services.AddEventLogMapping<MigrationCancelledDefinition>();
        services.AddEventLogMapping<MigrationCopiesFromChangedDefinition>();
        services.AddEventLogMapping<MigrationAcknowledgedDefinition>();
    }
}
