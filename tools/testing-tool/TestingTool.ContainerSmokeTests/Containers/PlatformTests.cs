namespace TestingTool.ContainerSmokeTests.Containers;

using System.Text.Json;
using NUnit.Framework;

class PlatformTests
{
    [Test]
    public async Task Primary_reports_the_audit_instance_online()
    {
        using var client = new HttpClient { BaseAddress = ContainerPlatformFixture.Platform.PrimaryUrl };
        using var remotes = JsonDocument.Parse(await client.GetStringAsync("/api/configuration/remotes"));

        Assert.That(remotes.RootElement.EnumerateArray().Select(r => r.GetProperty("status").GetString()), Is.EqualTo(new[] { "online" }));
    }

    [Test]
    public async Task Monitoring_answers()
    {
        using var client = new HttpClient { BaseAddress = ContainerPlatformFixture.Platform.MonitoringUrl };
        using var response = await client.GetAsync("/");

        Assert.That(response.IsSuccessStatusCode, Is.True);
    }
}
