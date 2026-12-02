namespace TestingTool.ContainerSmokeTests.Containers;

using TestingTool.ContainerSmokeTests;

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

/// <summary>The ServiceControl primary, audit and monitoring containers, started from one image tag. Nothing they depend on is started here.</summary>
sealed class ServiceControlPlatform : IAsyncDisposable
{
    const int PrimaryPort = 33333;
    const int AuditPort = 44444;
    const int MonitoringPort = 33633;
    const string AuditAlias = "servicecontrol-audit";

    readonly INetwork network;
    readonly IContainer primary;
    readonly IContainer audit;
    readonly IContainer monitoring;

    ServiceControlPlatform(INetwork network, IContainer primary, IContainer audit, IContainer monitoring)
    {
        this.network = network;
        this.primary = primary;
        this.audit = audit;
        this.monitoring = monitoring;
    }

    public Uri PrimaryUrl => new($"http://{primary.Hostname}:{primary.GetMappedPublicPort(PrimaryPort)}");
    public Uri AuditUrl => new($"http://{audit.Hostname}:{audit.GetMappedPublicPort(AuditPort)}");
    public Uri MonitoringUrl => new($"http://{monitoring.Hostname}:{monitoring.GetMappedPublicPort(MonitoringPort)}");

    /// <summary>What the smoke checks need on the primary. The caller's settings override these.</summary>
    static readonly Dictionary<string, string> PrimaryDefaults = new()
    {
        ["REMOTEINSTANCES"] = $$"""[{"api_uri":"http://{{AuditAlias}}:{{AuditPort}}/api"}]""",
        ["SERVICECONTROL_ALLOWMESSAGEEDITING"] = "true",
        ["SERVICECONTROL_ENABLEEXTERNALINTEGRATIONSPUBLISHING"] = "true"
    };

    public static async Task<ServiceControlPlatform> Start(ContainerTestSettings settings, CancellationToken cancellationToken = default)
    {
        var none = new Dictionary<string, string>();
        var network = new NetworkBuilder().Build();
        var primary = Build(settings, network, "servicecontrol", "servicecontrol", PrimaryPort, ContainerTestSettings.Merge(PrimaryDefaults, settings.Common, settings.Primary));
        var audit = Build(settings, network, "servicecontrol-audit", AuditAlias, AuditPort, ContainerTestSettings.Merge(none, settings.Common, settings.Audit));
        var monitoring = Build(settings, network, "servicecontrol-monitoring", "servicecontrol-monitoring", MonitoringPort, ContainerTestSettings.Merge(none, settings.Common, settings.Monitoring));
        var platform = new ServiceControlPlatform(network, primary, audit, monitoring);

        try
        {
            await network.CreateAsync(cancellationToken);
            await Task.WhenAll(primary.StartAsync(cancellationToken), audit.StartAsync(cancellationToken), monitoring.StartAsync(cancellationToken));
            return platform;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A container that never became healthy is explained by its own log, not by the wait timeout.
            var logs = await platform.GetLogs();
            await platform.DisposeAsync();
            throw new InvalidOperationException($"The ServiceControl containers did not start.{Environment.NewLine}{logs}", ex);
        }
    }

    public async Task<string> GetLogs()
    {
        var logs = new System.Text.StringBuilder();
        foreach (var (name, container) in new[] { ("primary", primary), ("audit", audit), ("monitoring", monitoring) })
        {
            logs.AppendLine($"===== {name} container log =====");
            try
            {
                var (stdout, stderr) = await container.GetLogsAsync();
                logs.AppendLine(stdout).AppendLine(stderr);
            }
            catch (Exception ex)
            {
                // The container may never have been created.
                logs.AppendLine($"(no log: {ex.Message})");
            }
        }

        return logs.ToString();
    }

    static IContainer Build(ContainerTestSettings settings, INetwork network, string repository, string alias, int port, Dictionary<string, string> environment)
    {
        var builder = new ContainerBuilder($"{settings.Registry}/{repository}:{settings.Tag}")
            .WithNetwork(network)
            .WithNetworkAliases(alias)
            .WithEnvironment(environment)
            .WithPortBinding(port, true)
            .WithCommand("--setup-and-run")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy());

        foreach (var mount in settings.Mounts)
        {
            builder = builder.WithBindMount(mount.HostPath, mount.ContainerPath, mount.ReadOnly ? AccessMode.ReadOnly : AccessMode.ReadWrite);
        }

        return builder.Build();
    }

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(primary.DisposeAsync().AsTask(), audit.DisposeAsync().AsTask(), monitoring.DisposeAsync().AsTask());
        await network.DisposeAsync();
    }
}
