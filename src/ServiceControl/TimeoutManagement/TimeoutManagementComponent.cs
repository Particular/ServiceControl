namespace ServiceControl.TimeoutManagement;

using Microsoft.Extensions.Hosting;
using Particular.ServiceControl;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Connection;
using ServiceControl.Infrastructure;
using ServiceControl.Transports;

/// <summary>
/// The primary instance's adapter for the timeout component. Everything with a dependency on the error domain,
/// such as the connection details and the error store lookup, lives here and not in the component.
/// </summary>
class TimeoutManagementComponent : ServiceControlComponent
{
    public override void Setup(Settings settings, IComponentInstallationContext context, IHostApplicationBuilder hostBuilder)
    {
        var runtime = TimeoutManagementRuntime.For(settings);

        if (runtime.IsActive)
        {
            context.CreateQueue(runtime.TimeoutSettings.Queue);
        }
    }

    public override void Configure(Settings settings, ITransportCustomization transportCustomization, IHostApplicationBuilder hostBuilder)
    {
        var runtime = TimeoutManagementRuntime.For(settings);

        if (!runtime.IsActive)
        {
            runtime.LogInactive(LoggerUtil.CreateStaticLogger<TimeoutManagementComponent>(settings.LoggingSettings.LogLevel));
            return;
        }

        hostBuilder.AddTimeoutManagement(runtime.TimeoutSettings, runtime.Persistence);

        hostBuilder.Services.AddPlatformConnectionProvider(new TimeoutManagementPlatformConnectionDetailsProvider(
            transportCustomization.ToTransportQualifiedQueueName(runtime.TimeoutSettings.Queue)));
    }
}
