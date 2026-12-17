namespace ServiceControl.TimeoutManagement.Tests;

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Persistence;

[TestFixture]
class HealthCheckRegistrationTests
{
    static string[] TagsOfTimeoutCheck(bool isDedicatedHost)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        builder.AddTimeoutManagement(new TimeoutManagementSettings { Queue = "primary.timeouts" }, new NoPersistence(), isDedicatedHost);

        using var provider = builder.Services.BuildServiceProvider();
        var registration = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single(r => r.Name == "timeout-ingestion");

        return [.. registration.Tags];
    }

    [Test]
    public void The_dedicated_host_is_unready_when_the_receiver_fails() =>
        Assert.That(TagsOfTimeoutCheck(isDedicatedHost: true), Does.Contain("ready"));

    [Test]
    public void The_primary_stays_ready_when_the_receiver_fails() =>
        Assert.That(TagsOfTimeoutCheck(isDedicatedHost: false), Does.Not.Contain("ready"));

    sealed class NoPersistence : ITimeoutManagementPersistence
    {
        public void AddPersistence(IServiceCollection services)
        {
        }

        public void AddInstaller(IServiceCollection services)
        {
        }

        public Task<bool> IsSetupComplete(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
