namespace ServiceControl.Hosting.Commands
{
    using System;
    using System.Runtime.InteropServices;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Logging;
    using Particular.ServiceControl;
    using Particular.ServiceControl.Hosting;
    using ServiceBus.Management.Infrastructure.Installers;
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Infrastructure;
    using ServiceControl.Persistence;
    using ServiceControl.TimeoutManagement;
    using ServiceControl.TimeoutManagement.Persistence;
    using Transports;

    class SetupCommand : AbstractCommand
    {
        public override async Task Execute(HostArguments args, Settings settings, CancellationToken cancellationToken = default)
        {
            if (args.ErrorIngestionOnly)
            {
                throw new Exception(
                    "--error-ingestion-only runs no setup: the queues and database belong to the normal instance, which provisions them. Start this worker with --error-ingestion-only alone, without --setup or --setup-and-run.");
            }

            settings.TimeoutManagementOnly = args.TimeoutManagementOnly;
            var timeoutManagement = TimeoutManagementRuntime.For(settings);

            var hostBuilder = Host.CreateApplicationBuilder();
            var componentSetupContext = new ComponentInstallationContext();

            if (args.TimeoutManagementOnly)
            {
                // The dedicated host owns only its queue and its schema. The error store belongs to the primary.
                timeoutManagement.RequireActiveForDedicatedHost();
                new TimeoutManagementComponent().Setup(settings, componentSetupContext, hostBuilder);
            }
            else
            {
                hostBuilder.AddServiceControlInstallers(settings);

                foreach (ServiceControlComponent component in ServiceControlMainInstance.Components)
                {
                    component.Setup(settings, componentSetupContext, hostBuilder);
                }
            }

            if (timeoutManagement.IsActive)
            {
                hostBuilder.AddTimeoutManagementInstaller(timeoutManagement.TimeoutSettings, timeoutManagement.Persistence);
            }

            using IHost host = hostBuilder.Build();

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                EventSourceCreator.Create();
            }

            await host.StartAsync(cancellationToken);

            if (args.SkipQueueCreation)
            {
                LoggerUtil.CreateStaticLogger<SetupCommand>().LogInformation("Skipping queue creation");
            }
            else
            {
                var transportSettings = settings.ToTransportSettings(componentSetupContext);
                transportSettings.RunCustomChecks = false;
                var transportCustomization = TransportFactory.Create(transportSettings);

                await transportCustomization.ProvisionQueues(transportSettings, componentSetupContext.Queues, cancellationToken);
            }

            await using (var scope = host.Services.CreateAsyncScope())
            {
                if (scope.ServiceProvider.GetService<IDatabaseMigrator>() is { } databaseMigrator)
                {
                    await databaseMigrator.ApplyMigrations(cancellationToken);
                }

                if (scope.ServiceProvider.GetService<IBodyStorageInstaller>() is { } bodyStorageInstaller)
                {
                    await bodyStorageInstaller.Provision(cancellationToken);
                }

                if (scope.ServiceProvider.GetService<ITimeoutManagementDatabaseMigrator>() is { } timeoutMigrator)
                {
                    await timeoutMigrator.ApplyMigrations(cancellationToken);
                }
            }

            await host.StopAsync(cancellationToken);
        }
    }
}