#if SAGA_TIMEOUTS_FEATURE
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using NServiceBus;

namespace TestingTool.SagaTimeouts;

/// <summary>
/// An NServiceBus endpoint in its own host, with the load endpoint's transport and its own saga storage.
/// It reports its saga timeouts to ServiceControl and takes timeout commands on its control queue.
/// </summary>
public sealed class SagaTimeoutsEndpoint(
    ServiceControlClient serviceControl,
    IConfiguration configuration,
    IOptions<TestingToolOptions> options,
    ILogger<SagaTimeoutsEndpoint> logger) : ISagaTimeoutsEndpoint, IHostedService
{
    public const string EndpointName = "TestingTool.SagaTimeouts";

    readonly SemaphoreSlim gate = new(1, 1);
    IHost? host;
    IMessageSession? session;

    public IMessageSession Session => session ?? throw new InvalidOperationException("The saga timeouts endpoint has not started.");

    public async Task<string?> EnsureStartedAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var connectionString = configuration.GetConnectionString(SagaTimeoutsSetup.ConnectionStringName);
            string connectionDetails;
            try
            {
                connectionDetails = await serviceControl.GetConnectionDetailsAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"The saga timeouts scenario could not read /api/connection from ServiceControl at {serviceControl.BaseUrl}: {ex.Message}";
            }

            if (SagaTimeoutsSetup.FindTimeoutManagementQueue(connectionDetails) is null)
            {
                return SagaTimeoutsSetup.MissingTimeoutManagementError(serviceControl.BaseUrl);
            }

            if (host is not null)
            {
                return null;
            }

            IHost? started = null;
            try
            {
                started = Create(connectionString, connectionDetails);
                await started.StartAsync(ct);
            }
            catch (Exception ex)
            {
                if (started is not null)
                {
                    await StopQuietly(started);
                }

                if (ex is OperationCanceledException)
                {
                    throw;
                }

                logger.LogError(ex, "The saga timeouts endpoint could not start");
                return $"The saga timeouts endpoint could not start: {ex.Message}";
            }

            host = started;
            session = started.Services.GetRequiredService<IMessageSession>();
            logger.LogInformation("The saga timeouts endpoint {Endpoint} is running", EndpointName);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    IHost Create(string? connectionString, string connectionDetails)
    {
        var settings = options.Value;
        var config = new EndpointConfiguration(EndpointName);
        config.AssemblyScanner().Disable = true;
        config.AddSaga<ManagedTimeoutSaga>();
        config.UseSerialization<SystemJsonSerializer>();
        config.SendFailedMessagesTo(settings.ErrorQueueName);
        var useSqlPersistence = !string.IsNullOrWhiteSpace(connectionString);
        NServiceBusEndpointExtensions.ConfigureTransport(config, configuration, useOutbox: useSqlPersistence);

        if (useSqlPersistence)
        {
            var persistence = config.UsePersistence<SqlPersistence>();
            persistence.SqlDialect<SqlDialect.MsSqlServer>();
            persistence.ConnectionBuilder(() => new SqlConnection(connectionString));
            config.EnableOutbox();
        }
        else
        {
            config.UsePersistence<LearningPersistence>()
                .SagaStorageDirectory(Path.Combine(Path.GetTempPath(), "TestingTool.SagaTimeouts"));
        }

        config.ServiceControlErrorInstanceQueue(settings.ServiceControlInputQueue);
        config.ServiceControlConnectionDetails(connectionDetails);
        config.ReportSagaTimeoutsToServiceControl();
        config.EnableInstallers();

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddNServiceBusEndpoint(config);
        return builder.Build();
    }

    static async Task StopQuietly(IHost partiallyStarted)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await partiallyStarted.StopAsync(limit.Token);
        }
        catch
        {
            // The startup error is the one to report.
        }
        finally
        {
            partiallyStarted.Dispose();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var current = Interlocked.Exchange(ref host, null);
        if (current is null)
        {
            return;
        }

        try
        {
            await current.StopAsync(cancellationToken);
        }
        finally
        {
            current.Dispose();
        }
    }
}
#endif
