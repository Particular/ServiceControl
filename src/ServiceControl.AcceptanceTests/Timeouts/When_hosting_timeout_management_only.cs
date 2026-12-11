namespace ServiceControl.AcceptanceTests.Timeouts
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Runtime.Loader;
    using System.Threading.Tasks;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Logging;
    using NServiceBus;
    using NUnit.Framework;
    using Particular.ServiceControl.Hosting;
    using ServiceBus.Management.Infrastructure.Settings;
    using ServiceControl.AcceptanceTesting;
    using ServiceControl.Hosting.Commands;
    using ServiceControl.Infrastructure;
    using ServiceControl.Persistence;
    using ServiceControl.TimeoutManagement.Persistence;

    class When_hosting_timeout_management_only : AcceptanceTest
    {
        [Test]
        public async Task Should_run_only_the_timeout_component()
        {
            var settings = await CreateSettings();

            var host = TimeoutManagementOnlyCommand.BuildHost(settings);

            try
            {
                var hostedServices = host.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToArray();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(host.Services.GetService<IMessageSession>(), Is.Null, "the host must not run an NServiceBus endpoint");
                    Assert.That(host.Services.GetService<ITimeoutManagementStore>(), Is.Not.Null);
                    Assert.That(host.Services.GetService<IFailedMessageQueryDataStore>(), Is.Null, "the host must not open the error store");
                    Assert.That(host.Services.GetService<IRetentionSweeper>(), Is.Null);

                    Assert.That(hostedServices, Is.EquivalentTo(ExpectedHostedServices),
                        "the set of hosted services in the timeout management only host changed. Every one of these runs on every "
                        + "timeout host, so decide whether that is safe before updating this list.");
                }
            }
            finally
            {
                await host.DisposeAsync();
            }
        }

        [Test]
        public async Task Should_refuse_when_the_storage_cannot_store_timeouts()
        {
            var settings = new Settings(TransportIntegration.TypeName, "RavenDB", CreateLoggingSettings(), forwardErrorMessages: false, errorRetentionPeriod: TimeSpan.FromDays(10));

            var exception = Assert.Throws<Exception>(() => TimeoutManagementOnlyCommand.BuildHost(settings));

            Assert.That(exception.Message, Does.Contain("SQL Server or PostgreSQL"));
        }

        static readonly string[] ExpectedHostedServices =
        [
            "GenericWebHostService",
            "StartupCheckHostedService",
            "ParkedMessageReplayService",   // replays parked messages under a lease before the receiver starts
            "TimeoutIngestion",             // the reason this host exists
            "TimeoutRetentionService",      // takes the retention lease before each batch
            "HealthCheckPublisherHostedService"
        ];

        async Task<Settings> CreateSettings()
        {
            var settings = new Settings(TransportIntegration.TypeName, StorageConfiguration.StorageType,
                CreateLoggingSettings(), forwardErrorMessages: false, errorRetentionPeriod: TimeSpan.FromDays(10))
            {
                InstanceName = $"TimeoutsOnly.{Guid.NewGuid():n}",
                TransportConnectionString = TransportIntegration.ConnectionString,
                MaximumConcurrencyLevel = 2,
                AssemblyLoadContextResolver = static _ => AssemblyLoadContext.Default
            };

            await StorageConfiguration.CustomizeSettings(settings);

            return settings;
        }

        static LoggingSettings CreateLoggingSettings()
        {
            var logPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(logPath);
            return new LoggingSettings(Settings.SettingsRootNamespace, defaultLevel: LogLevel.Debug, logPath: logPath);
        }
    }
}
