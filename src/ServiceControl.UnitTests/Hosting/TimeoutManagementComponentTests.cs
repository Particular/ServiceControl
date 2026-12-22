namespace ServiceControl.UnitTests.Hosting;

using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NServiceBus.CustomChecks;
using NUnit.Framework;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.TimeoutManagement;

[TestFixture]
class TimeoutManagementComponentTests
{
    [Test]
    public async Task A_component_that_is_disabled_clears_a_previous_availability_failure()
    {
        var settings = new Settings(transportType: "LearningTransport", storageType: "SQLServer", errorRetentionPeriod: TimeSpan.FromDays(10))
        {
            TimeoutManagementCustomization = timeoutSettings => timeoutSettings with { Enabled = false }
        };

        using var provider = Configure(settings).BuildServiceProvider();
        var check = provider.GetServices<ICustomCheck>().Single();

        Assert.That(check.Id, Is.EqualTo("TimeoutManagement.Availability"));
        Assert.That((await check.PerformCheck()).HasFailed, Is.False);
    }

    [Test]
    public void A_component_that_the_storage_cannot_run_reports_nothing()
    {
        var settings = new Settings(transportType: "LearningTransport", storageType: "RavenDB", errorRetentionPeriod: TimeSpan.FromDays(10));

        var services = Configure(settings);

        Assert.That(services.Any(d => d.ServiceType == typeof(ICustomCheck)), Is.False);
    }

    // The component is inactive in both cases, so it needs no transport.
    static IServiceCollection Configure(Settings settings)
    {
        var hostBuilder = Host.CreateApplicationBuilder();

        new TimeoutManagementComponent().Configure(settings, transportCustomization: null, hostBuilder);

        return hostBuilder.Services;
    }
}
