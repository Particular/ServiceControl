namespace ServiceControl.AcceptanceTests.TestSupport
{
    using System;
    using System.IO;
    using System.Net.Http;
    using System.Runtime.Loader;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using AcceptanceTesting;
    using AcceptanceTesting.ForwardedHeaders;
    using Hosting.Auth;
    using Hosting.Commands;
    using Hosting.Https;
    using Infrastructure.DomainEvents;
    using Infrastructure.WebApi;
    using Microsoft.AspNetCore.Builder;
    using Microsoft.AspNetCore.TestHost;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Logging;
    using NServiceBus;
    using NServiceBus.AcceptanceTesting;
    using NServiceBus.AcceptanceTesting.Customization;
    using NServiceBus.AcceptanceTesting.Support;
    using Particular.ServiceControl;
    using Particular.ServiceControl.Hosting;
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Federation;
    using ServiceControl.Infrastructure;
    using LogLevel = Microsoft.Extensions.Logging.LogLevel;

    public class ServiceControlComponentRunner : ComponentRunner, IAcceptanceTestInfrastructureProvider
    {
        public ServiceControlComponentRunner(ITransportIntegration transportToUse, IAcceptanceTestStorageConfiguration persistenceToUse, Action<Settings> setSettings, Action<EndpointConfiguration> customConfiguration, Action<IHostApplicationBuilder> hostBuilderCustomization, Action<IHostApplicationBuilder> hostBuilderCustomizationBeforeServiceControl)
        {
            this.transportToUse = transportToUse;
            this.persistenceToUse = persistenceToUse;
            this.customConfiguration = customConfiguration;
            this.hostBuilderCustomization = hostBuilderCustomization;
            this.hostBuilderCustomizationBeforeServiceControl = hostBuilderCustomizationBeforeServiceControl;
            this.setSettings = setSettings;
        }

        public override string Name { get; } = $"{nameof(ServiceControlComponentRunner)}";
        public Settings Settings { get; private set; }
        public HttpClient HttpClient { get; private set; }
        public IServiceProvider ServiceProvider { get; private set; }
        public JsonSerializerOptions SerializerOptions => Infrastructure.WebApi.SerializerOptions.Default;
        public IDomainEvents DomainEvents { get; private set; }

        public async Task Initialize(RunDescriptor run)
        {
            using var _ = await persistenceToUse.UseDatabaseLifecycleLock();
            await InitializeServiceControlCore(run.ScenarioContext);
        }

        async Task InitializeServiceControlCore(ScenarioContext context)
        {
            var logPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(logPath);
            var loggingSettings = new LoggingSettings(Settings.SettingsRootNamespace, defaultLevel: LogLevel.Debug, logPath: logPath);
            LoggerUtil.ActiveLoggers = Loggers.Test;

            var settings = new Settings(transportToUse.TypeName, persistenceToUse.PersistenceType, loggingSettings, forwardErrorMessages: false, errorRetentionPeriod: TimeSpan.FromDays(10))
            {
                InstanceName = instanceName,
                AllowMessageEditing = true,
                ForwardErrorMessages = false,
                TransportConnectionString = transportToUse.ConnectionString,
                ProcessRetryBatchesFrequency = TimeSpan.FromSeconds(2),
                TimeToRestartErrorIngestionAfterFailure = TimeSpan.FromSeconds(2),
                MaximumConcurrencyLevel = 2,
                DisableHealthChecks = true,
                MessageFilter = messageContext =>
                {
                    var headers = messageContext.Headers;
                    var id = messageContext.NativeMessageId;
                    var logger = LoggerUtil.CreateStaticLogger<ServiceControlComponentRunner>(loggingSettings.LogLevel);
                    headers.TryGetValue(Headers.MessageId, out var originalMessageId);
                    logger.LogDebug("OnMessage for message '{MessageId}'({OriginalMessageId})", id, originalMessageId ?? string.Empty);

                    //Do not filter out CC, SA and HB messages as they can't be stamped
                    if (headers.TryGetValue(Headers.EnclosedMessageTypes, out var messageTypes)
                        && (messageTypes.StartsWith("ServiceControl.Contracts") || messageTypes.StartsWith("ServiceControl.EndpointPlugin")))
                    {
                        return false;
                    }

                    //Do not filter out subscribe messages as they can't be stamped
                    if (headers.TryGetValue(Headers.MessageIntent, out var intent)
                        && intent == MessageIntent.Subscribe.ToString())
                    {
                        return false;
                    }

                    var currentSession = context.TestRunId.ToString();
                    if (!headers.TryGetValue("SC.SessionID", out var session) || session != currentSession)
                    {
                        logger.LogDebug("Discarding message '{MessageId}'({OriginalMessageId}) because it's session id is '{SessionId}' instead of '{CurrentSessionId}'", id, originalMessageId ?? string.Empty, session, currentSession);
                        return true;
                    }

                    return false;
                },
                AssemblyLoadContextResolver = static _ => AssemblyLoadContext.Default
            };

            await persistenceToUse.CustomizeSettings(settings);

            setSettings(settings);
            Settings = settings;

            using (new DiagnosticTimer($"Creating infrastructure for {instanceName}"))
            {
                var setupCommand = new SetupCommand();
                await setupCommand.Execute(new HostArguments([]), settings);
            }

            var configuration = new EndpointConfiguration(instanceName);
            configuration.CustomizeServiceControlEndpointTesting(context);

            customConfiguration(configuration);

            using (new DiagnosticTimer($"Starting ServiceControl {instanceName}"))
            {
                var hostBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    // Force the DI container to run the dependency resolution check to verify all dependencies can be resolved
                    EnvironmentName = Environments.Development
                });

                hostBuilder.Services.AddScenarioContext(context);

                hostBuilderCustomizationBeforeServiceControl(hostBuilder);

                hostBuilder.AddServiceControlAuthentication(settings.OpenIdConnectSettings);
                hostBuilder.AddServiceControlAuthorization(settings.OpenIdConnectSettings);
                hostBuilder.AddServiceControl(settings, configuration);
                hostBuilder.AddServiceControlHttps(settings.HttpsSettings);
                hostBuilder.AddServiceControlApi(settings.CorsSettings, settings.EnableFederation);

                // AddServiceControl clears all logging providers, so we need to re-add the context appender after it
                hostBuilder.Logging.AddContextAppender(context);
                hostBuilder.AddServiceControlTesting(settings);

                hostBuilderCustomization(hostBuilder);

                if (settings.EnableFederation)
                {
                    hostBuilder.Services.AddServiceControlFederation(settings.CreateFederationSettings());
                }

                host = hostBuilder.Build();

                if (settings.EnableFederation)
                {
                    host.UseServiceControlFederationLocalMember();
                }

                host.UseTestRemoteIp();
                host.UseServiceControlAuthentication(settings.OpenIdConnectSettings.Enabled);
                host.UseServiceControl(settings.ForwardedHeadersSettings, settings.HttpsSettings);
                if (settings.EnableFederation)
                {
                    host.MapServiceControlFederation();
                }

                await host.StartAsync();
                DomainEvents = host.Services.GetRequiredService<IDomainEvents>();
                // Bring this back and look into the base address of the client
                ServiceProvider = host.Services;

                HttpClient = host.GetTestServer().CreateClient();
            }
        }

        public override async Task Stop(CancellationToken cancellationToken = default)
        {
            // The scenario passes the test's own token here, which has already fired when the test timed out.
            // Stopping with it aborts the host mid-shutdown, and the exception that produces replaces the
            // timeout as the reported failure. Shutdown gets its own budget instead.
            using var shutdown = new CancellationTokenSource(ShutdownTimeout);

            using (new DiagnosticTimer($"Test TearDown for {instanceName}"))
            {
                await host.StopAsync(shutdown.Token);
                HttpClient.Dispose();
                await host.DisposeAsync();
                await persistenceToUse.Cleanup(shutdown.Token);
            }
        }

        static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(30);

        WebApplication host;
        readonly ITransportIntegration transportToUse;
        readonly IAcceptanceTestStorageConfiguration persistenceToUse;
        readonly Action<Settings> setSettings;
        readonly Action<EndpointConfiguration> customConfiguration;
        readonly Action<IHostApplicationBuilder> hostBuilderCustomization;
        readonly Action<IHostApplicationBuilder> hostBuilderCustomizationBeforeServiceControl;
        readonly string instanceName = Settings.DEFAULT_INSTANCE_NAME;
    }
}