namespace ServiceControl.TimeoutManagement;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Particular.ServiceControl;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Connection;
using ServiceControl.Infrastructure;
using ServiceControl.TimeoutManagement.Api;
using ServiceControl.Transports;

/// <summary>
/// The primary instance's adapter for the timeout component. Everything with a dependency on the error domain,
/// such as the connection details and the error store lookup, lives here and not in the component.
/// </summary>
class TimeoutManagementComponent : ServiceControlComponent
{
    // The queue is provisioned with the schema by TimeoutManagementProvisioner, so that a failure to create it cannot fail the setup of the error component.
    public override void Setup(Settings settings, IComponentInstallationContext context, IHostApplicationBuilder hostBuilder)
    {
    }

    public override void Configure(Settings settings, ITransportCustomization transportCustomization, IHostApplicationBuilder hostBuilder)
    {
        var runtime = TimeoutManagementRuntime.For(settings);
        var logger = LoggerUtil.CreateStaticLogger<TimeoutManagementComponent>(settings.LoggingSettings.LogLevel);

        if (!runtime.IsActive)
        {
            runtime.LogInactive(logger);
        }

        if (!runtime.IsActive || !runtime.IsReady(logger))
        {
            // The routes are removed too, so an inactive component answers 404 on /api/timeouts/protocol and is not offered in /api/my/routes.
            hostBuilder.Services.Configure<MvcOptions>(options => options.Conventions.Add(new RemoveTimeoutManagementRoutesConvention()));

            if (runtime.IsActive || !runtime.TimeoutSettings.Enabled)
            {
                // Report a pass when disabled to clear any previously persisted failure.
                hostBuilder.Services.AddInactiveTimeoutManagementCheck(runtime.NotReadyReason);
            }

            return;
        }

        logger.LogInformation("Timeout management is active. Timeout events are received on queue {Queue} and stored in schema {Schema}", runtime.TimeoutSettings.Queue, runtime.Schema);

        hostBuilder.AddTimeoutManagement(runtime.TimeoutSettings, runtime.Persistence);

        hostBuilder.Services.AddPlatformConnectionProvider(new TimeoutManagementPlatformConnectionDetailsProvider(
            transportCustomization.ToTransportQualifiedQueueName(runtime.TimeoutSettings.Queue)));
    }
}
