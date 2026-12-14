namespace TestingTool.ContainerSmokeTests.Containers;

using TestingTool.ContainerSmokeTests;

using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NUnit.Framework;
using TestingTool.Contracts;
using TestingTool.Smoke;

/// <summary>Runs the testing tool's smoke checks, hosted in this process, against the containers.</summary>
class SmokeTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Test, CancelAfter(20 * 60 * 1000)]
    public async Task Every_automated_smoke_check_passes()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var platform = ContainerPlatformFixture.Platform;
        var settings = ContainerPlatformFixture.Settings;

        // Environment variables because Program reads its configuration before a test factory can add any.
        using var _ = new EnvironmentVariables(new()
        {
            ["ConnectionStrings__transport"] = settings.TransportConnectionString,
            ["TestingTool__ServiceControlApiUrl"] = platform.PrimaryUrl.ToString(),
            ["TestingTool__MonitoringApiUrl"] = platform.MonitoringUrl.ToString(),
            ["TestingTool__RequireTransport"] = "true"
        });

        await using var tool = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            if (SmokeCheckSelection.FindSkipReason(settings) is { } reason)
            {
                TestContext.Progress.WriteLine(reason);
                TestContext.Out.WriteLine(reason);
            }

            host.ConfigureTestServices(services =>
            {
                services.RemoveAll<IReadOnlyList<SmokeCheck>>();
                services.AddSingleton(sp => SmokeCheckSelection.Select(sp.GetRequiredService<SmokeChecks>().Create(), settings));
            });
        });
        using var client = tool.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(1);

        using (var start = await client.PostAsync("/api/smoke/start", null, cancellationToken))
        {
            Assert.That(start.IsSuccessStatusCode, Is.True, await start.Content.ReadAsStringAsync(cancellationToken));
        }

        SmokeRunInfo run;
        do
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            run = (await client.GetFromJsonAsync<SmokeRunInfo>("/api/smoke", Json, cancellationToken))!;
        } while (run.Running);

        var notPassed = run.Checks
            .Where(c => c.Status is not (SmokeCheckStatus.Passed or SmokeCheckStatus.Manual))
            .Select(c => $"{c.Id}: {c.Status} - {c.Detail}")
            .ToList();

        Assert.That(notPassed, Is.Empty, string.Join(Environment.NewLine, notPassed));
        Assert.That(run.Checks.Count(c => c.Status == SmokeCheckStatus.Passed), Is.GreaterThan(0), "No smoke check ran.");
    }

    sealed class EnvironmentVariables : IDisposable
    {
        readonly Dictionary<string, string?> previous = [];

        public EnvironmentVariables(Dictionary<string, string?> values)
        {
            foreach (var (name, value) in values)
            {
                previous[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        public void Dispose()
        {
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
