namespace ServiceControl.Hosting.Commands
{
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Hosting.WindowsServices;
    using Microsoft.Extensions.Logging;
    using Particular.ServiceControl;
    using Particular.ServiceControl.Hosting;
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Hosting;
    using ServiceControl.Hosting.Auth;
    using ServiceControl.Hosting.Https;
    using ServiceControl.Infrastructure;
    using ServiceControl.Infrastructure.Health;
    using ServiceControl.Infrastructure.WebApi;
    using ServiceControl.TimeoutManagement;
    using ServiceControl.Transports;

    /// <summary>
    /// Runs a host that does nothing but the timeout component: its queue ingestion, its API, command dispatch and its
    /// background jobs. It builds no error ingestion, retries, heartbeat monitoring or integration events, and it
    /// opens no error store. Every piece of component state is in the database, so several of these hosts can share
    /// one database. See docs/timeout-management.md and docs/primary-instance-scale-out.md.
    /// </summary>
    class TimeoutManagementOnlyCommand : AbstractCommand
    {
        public override async Task Execute(HostArguments args, Settings settings, CancellationToken cancellationToken = default)
        {
            await using var app = BuildHost(settings);

            await app.RunAsync(cancellationToken);
        }

        internal static WebApplication BuildHost(Settings settings, Action<WebApplicationBuilder> customize = null)
        {
            settings.TimeoutManagementOnly = true;

            var runtime = TimeoutManagementRuntime.For(settings);
            runtime.RequireActiveForDedicatedHost();

            if (!runtime.IsReady(LoggerUtil.CreateStaticLogger<TimeoutManagementOnlyCommand>(settings.LoggingSettings.LogLevel)))
            {
                throw new Exception($"--timeout-management-only cannot run: {runtime.NotReadyReason}. Run --setup --timeout-management-only first.");
            }

            var hostBuilder = WebApplication.CreateBuilder();

            hostBuilder.Logging.ClearProviders();
            hostBuilder.Logging.ConfigureLogging(settings.LoggingSettings.LogLevel);

            hostBuilder.AddServiceControlAuthentication(settings.OpenIdConnectSettings);
            hostBuilder.AddServiceControlAuthorization(settings.OpenIdConnectSettings);
            hostBuilder.AddServiceControlHttps(settings.HttpsSettings);

            var services = hostBuilder.Services;

            var installationContext = new ComponentInstallationContext();
            var transportSettings = settings.ToTransportSettings(installationContext);
            transportSettings.MaxConcurrency ??= 10;
            var transportCustomization = TransportFactory.Create(transportSettings);
            transportCustomization.AddTransportForPrimary(services, transportSettings);

            services.Configure<HostOptions>(options => options.ShutdownTimeout = settings.ShutdownTimeout);
            services.AddSingleton(settings);
            services.AddStartupChecks();
            services.AddHttpLogging();

            hostBuilder.AddTimeoutManagement(runtime.TimeoutSettings, runtime.Persistence, isDedicatedHost: true);
            hostBuilder.AddTimeoutManagementApi(settings.CorsSettings);

            if (WindowsServiceHelpers.IsWindowsService())
            {
                hostBuilder.AddWindowsServiceWithRequestTimeout();
            }

            customize?.Invoke(hostBuilder);

            var app = hostBuilder.Build();

            app.UseServiceControl(settings.ForwardedHeadersSettings, settings.HttpsSettings);
            app.UseServiceControlAuthentication(settings.OpenIdConnectSettings.Enabled);

            // Set here rather than passed to RunAsync, so a caller that starts the host itself gets the configured address.
            app.Urls.Clear();
            app.Urls.Add(settings.RootUrl);

            return app;
        }
    }
}
