namespace ServiceControl.MultiInstance.AcceptanceTests.TestSupport
{
    using System;
    using System.Collections.Generic;
    using System.Net.Http;
    using System.Reflection;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using AcceptanceTesting;
    using Microsoft.AspNetCore.TestHost;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using NServiceBus.AcceptanceTesting;
    using NServiceBus.AcceptanceTesting.Support;
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.Federation.Members;
    using AuditInstanceSettings = ServiceControl.Audit.Infrastructure.Settings.Settings;
    using AuditInstanceTestsSupport = ServiceControl.Audit.AcceptanceTests.TestSupport;
    using EndpointConfiguration = NServiceBus.EndpointConfiguration;
    using PrimaryInstanceSettings = ServiceBus.Management.Infrastructure.Settings.Settings;
    using PrimaryInstanceTestsSupport = ServiceControl.AcceptanceTests.TestSupport;

    class ServiceControlComponentRunner : ComponentRunner, IAcceptanceTestInfrastructureProviderMultiInstance
    {
        public ServiceControlComponentRunner(ITransportIntegration transportToUse,
            Action<EndpointConfiguration> customPrimaryEndpointConfiguration,
            Action<EndpointConfiguration> customAuditEndpointConfiguration,
            Action<Settings> customServiceControlSettings,
            Action<Audit.Infrastructure.Settings.Settings> customServiceControlAuditSettings,
            Action<IHostApplicationBuilder> primaryHostBuilderCustomization,
            Action<IHostApplicationBuilder> auditHostBuilderCustomization)
        {
            this.customServiceControlSettings = customServiceControlSettings;
            this.customServiceControlAuditSettings = customServiceControlAuditSettings;
            this.customAuditEndpointConfiguration = customAuditEndpointConfiguration;
            this.customPrimaryEndpointConfiguration = customPrimaryEndpointConfiguration;
            this.transportToUse = transportToUse;
            this.primaryHostBuilderCustomization = primaryHostBuilderCustomization;
            this.auditHostBuilderCustomization = auditHostBuilderCustomization;
        }

        public override string Name { get; } = $"{nameof(ServiceControlComponentRunner)}";
        public Dictionary<string, HttpClient> HttpClients { get; } = [];
        public Dictionary<string, JsonSerializerOptions> SerializerOptions { get; } = [];
        public Dictionary<string, dynamic> SettingsPerInstance { get; } = [];

        public Dictionary<string, TestServer> TestServerPerRemoteInstance { get; } = [];

        public async Task Initialize(RunDescriptor run)
        {
            SettingsPerInstance.Clear();
            storage = new SharedRavenStorageConfiguration();

            // The way we are setting up things here means we assume there is only one remote instance. Should we move away from this approach
            // parts of the logic in this class would have to be augmented to dynamically spin up multiple audit instances based on some configuration
            // currently we don't need that so YAGNI.
            auditInstanceComponentRunner = new AuditInstanceTestsSupport.ServiceControlComponentRunner(
                transportToUse,
                storage, auditSettings =>
                {
                    auditSettings.ServiceControlQueueAddress = PrimaryInstanceSettings.DEFAULT_INSTANCE_NAME;
                    customServiceControlAuditSettings(auditSettings);
                    SettingsPerInstance[AuditInstanceSettings.DEFAULT_INSTANCE_NAME] = auditSettings;
                }, auditEndpointConfiguration =>
                {
                    customAuditEndpointConfiguration(auditEndpointConfiguration);
                },
                _ => { },
                auditHostBuilder => auditHostBuilderCustomization(auditHostBuilder));
            typeof(ScenarioContext).GetProperty("CurrentEndpoint", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(run.ScenarioContext, AuditInstanceSettings.DEFAULT_INSTANCE_NAME);
            await auditInstanceComponentRunner.Initialize(run);

            HttpClients[AuditInstanceSettings.DEFAULT_INSTANCE_NAME] = auditInstanceComponentRunner.HttpClient;
            SerializerOptions[AuditInstanceSettings.DEFAULT_INSTANCE_NAME] = auditInstanceComponentRunner.SerializerOptions;
            var auditInstance = new RemoteInstanceSetting(auditInstanceComponentRunner.InstanceTestServer.BaseAddress.ToString());
            TestServerPerRemoteInstance[auditInstance.InstanceId] = auditInstanceComponentRunner.InstanceTestServer;

            primaryInstanceComponentRunner = new PrimaryInstanceTestsSupport.ServiceControlComponentRunner(
                transportToUse,
                storage, primarySettings =>
                {
                    primarySettings.RemoteInstances = [auditInstance];
                    customServiceControlSettings(primarySettings);
                    SettingsPerInstance[PrimaryInstanceSettings.DEFAULT_INSTANCE_NAME] = primarySettings;
                },
                primaryEndpointConfiguration =>
                {
                    customPrimaryEndpointConfiguration(primaryEndpointConfiguration);
                },
                primaryHostBuilder =>
                {
                    // The http message invoker is a singleton and can invoke any arbitrary destination. Hard wiring things to the audit instance
                    // is not ideal. Once we are introducing more instances than just the audit and the primary this code would have to change.
                    // For example one way to deal with this is to have a custom invoker that figures out the right target based on the base address
                    // in the request URI.
                    primaryHostBuilder.Services.AddKeyedSingleton("Forwarding", () => auditInstanceComponentRunner.InstanceTestServer.CreateHandler());
                    foreach (var remoteInstance in ((PrimaryInstanceSettings)SettingsPerInstance[PrimaryInstanceSettings.DEFAULT_INSTANCE_NAME]).RemoteInstances)
                    {
                        if (TestServerPerRemoteInstance.TryGetValue(remoteInstance.InstanceId, out var testServer))
                        {
                            primaryHostBuilder.Services.AddKeyedSingleton(remoteInstance.InstanceId, () => testServer.CreateHandler());
                        }
                        else
                        {
                            primaryHostBuilder.Services.AddKeyedSingleton<Func<HttpMessageHandler>>(remoteInstance.InstanceId, () => throw new InvalidOperationException($"There is no registered HttpMessageHandler factory for instance {remoteInstance.BaseAddress}."));
                        }
                    }

                    var remoteInstances = ((PrimaryInstanceSettings)SettingsPerInstance[PrimaryInstanceSettings.DEFAULT_INSTANCE_NAME]).RemoteInstances;
                    primaryHostBuilder.Services
                        .AddHttpClient(MemberGateway.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(provider => new RemoteInstanceRoutingHandler(provider, remoteInstances));

                    primaryHostBuilderCustomization(primaryHostBuilder);
                },
                _ => { });
            typeof(ScenarioContext).GetProperty("CurrentEndpoint", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(run.ScenarioContext, PrimaryInstanceSettings.DEFAULT_INSTANCE_NAME);
            await primaryInstanceComponentRunner.Initialize(run);

            HttpClients[PrimaryInstanceSettings.DEFAULT_INSTANCE_NAME] = primaryInstanceComponentRunner.HttpClient;
            SerializerOptions[PrimaryInstanceSettings.DEFAULT_INSTANCE_NAME] = primaryInstanceComponentRunner.SerializerOptions;
        }

        public override async Task Stop(CancellationToken cancellationToken = default)
        {
            await auditInstanceComponentRunner.Stop(cancellationToken);
            await primaryInstanceComponentRunner.Stop(cancellationToken);
            await storage.Cleanup(cancellationToken);
        }

        ITransportIntegration transportToUse;
        Action<EndpointConfiguration> customPrimaryEndpointConfiguration;
        Action<EndpointConfiguration> customAuditEndpointConfiguration;
        Action<Audit.Infrastructure.Settings.Settings> customServiceControlAuditSettings;
        Action<IHostApplicationBuilder> primaryHostBuilderCustomization;
        Action<IHostApplicationBuilder> auditHostBuilderCustomization;
        Action<Settings> customServiceControlSettings;
        SharedRavenStorageConfiguration storage;
        Audit.AcceptanceTests.TestSupport.ServiceControlComponentRunner auditInstanceComponentRunner;
        PrimaryInstanceTestsSupport.ServiceControlComponentRunner primaryInstanceComponentRunner;
    }
}