namespace ServiceControl.Migration.AcceptanceTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NServiceBus.Unicast.Subscriptions;
using NServiceBus.Unicast.Subscriptions.MessageDrivenSubscriptions;
using NUnit.Framework;
using Particular.LicensingComponent.BrokerThroughput;
using Particular.LicensingComponent.Contracts;
using Particular.LicensingComponent.Persistence;
using Raven.Client.Documents.Commands.Batches;
using Raven.Client.Documents.Operations;
using ServiceControl.Persistence.EFCore;
using Particular.ServiceControl.Hosting;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.AcceptanceTesting.InfrastructureConfig;
using ServiceControl.Contracts.CustomChecks;
using ServiceControl.Hosting.Commands;
using ServiceControl.Infrastructure.WebApi;
using ServiceControl.Migration.Checks;
using ServiceControl.MessageFailures;
using ServiceControl.Monitoring;
using ServiceControl.Notifications;
using ServiceControl.Operations;
using ServiceControl.Operations.BodyStorage;
using ServiceControl.Persistence;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.Abstractions;
using ServiceControl.Persistence.EFCore.DbContexts;
using ServiceControl.Persistence.EFCore.Entities;
using ServiceControl.Persistence.EFCore.Implementation;
using ServiceControl.Persistence.EFCore.Infrastructure;
using ServiceControl.Persistence.Infrastructure;
using ServiceControl.Persistence.MessageRedirects;
using ServiceControl.Persistence.Tests;
using ServiceControl.Recoverability;
using ServiceControl.Transports.BrokerThroughput;
using TestHelper;
// Aliased rather than imported: Raven.Client.Documents carries LINQ extensions that collide with EF Core's.
using IDocumentStore = Raven.Client.Documents.IDocumentStore;
using IndexCreation = Raven.Client.Documents.Indexes.IndexCreation;

// No base class: the persistence test bases sit in projects that cannot see RavenDB.
abstract class MigrationAcceptanceTest
{
    protected const string EndpointSettingsUrl = "api/endpointssettings";

    readonly AcceptanceTestStorageConfiguration StorageConfiguration = new();
    readonly List<string> setVariables = [];
    CancellationTokenSource hostCancellation;
    Task runningHost;
    IServiceProvider hostServices;

    ServiceProvider targetServices;
    IMigrationCheckpointStore targetCheckpointStore;
    readonly FakeBrokerThroughputQuery brokerQuery = new();

    // RavenDB refuses an incremental time series whose name does not start with "INC:".
    // It must equal LicensingDataStore.ThroughputTimeSeriesName, which is internal to the RavenDB persister.
    const string ThroughputTimeSeriesName = "INC: throughput data";

    protected Settings Settings { get; private set; }
    protected HttpClient HttpClient { get; private set; }
    protected (string ServerUrl, string PrimaryDatabase, string ThroughputDatabase) Source { get; private set; }
    protected IDocumentStore SourceStore { get; private set; }

    protected IMigrationTarget Target { get; private set; }

    protected InMemoryBodyStoragePersistence RecordedBodies { get; } = new();

    [SetUp]
    public async Task SetUp()
    {
        Source = await MigrationSourceServer.CreateDatabases();
        SourceStore = await (await MigrationSourceServer.GetInstance()).Connect();

        SetSourceVariable("SERVICECONTROL_RAVENDB_CONNECTIONSTRING", Source.ServerUrl);
        SetSourceVariable("SERVICECONTROL_RAVENDB_DATABASENAME", Source.PrimaryDatabase);
        SetSourceVariable("LICENSINGCOMPONENT_RAVENDB_THROUGHPUTDATABASENAME", Source.ThroughputDatabase);
        SetSourceVariable("SERVICECONTROL_ERRORRETENTIONPERIOD", "10.00:00:00");
#if DEBUG
        // Cleared because a developer who set it to smoke test the migration would let every test past the release check, which only the test host's own AllowUnreleasedMigration registration may do.
        SetSourceVariable(RunCommand.AllowUnreleasedMigrationVariable, null);
#endif

        // Settings.Port has no public setter, so the port has to come in as the environment variable a customer would set.
        SetSourceVariable("SERVICECONTROL_PORT", PortUtility.GetAssignedOrAvailablePort(33500).ToString(CultureInfo.InvariantCulture));

        var transport = new ConfigureEndpointLearningTransport();

        Settings = new Settings(
            transportType: transport.TypeName,
            storageType: StorageConfiguration.StorageType,
            forwardErrorMessages: false,
            errorRetentionPeriod: TimeSpan.FromDays(10))
        {
            TransportConnectionString = transport.ConnectionString
        };

        await StorageConfiguration.CustomizeSettings(Settings);

        // The migration reads indexes that only a run of ServiceControl on RavenDB deploys.
        await IndexCreation.CreateIndexesAsync(await SourcePersisterAssembly(), SourceStore, database: Source.PrimaryDatabase);
        await new SetupCommand().Execute(new HostArguments([]), Settings);

        HttpClient = new HttpClient { BaseAddress = new Uri(Settings.RootUrl) };

        var targetServiceCollection = new ServiceCollection();
        targetServiceCollection.AddLogging();
        targetServiceCollection.AddMetrics();
        targetServiceCollection.AddPersistence(Settings);
        targetServiceCollection.AddSingleton<IBodyStoragePersistence>(RecordedBodies);
        targetServiceCollection.AddSingleton(new NServiceBus.CriticalError((_, _) => Task.CompletedTask));
        targetServiceCollection.AddSingleton<IHostApplicationLifetime, UnstartedApplicationLifetime>();
        targetServices = targetServiceCollection.BuildServiceProvider();

        Target = targetServices.GetRequiredService<IMigrationTarget>();
        targetCheckpointStore = targetServices.GetRequiredService<IMigrationCheckpointStore>();
        await Target.Open();
    }

    // The variables go first because they are process wide: a failure in the cleanup below must not leave them set for the next test.
    [TearDown]
    public async Task TearDown()
    {
        foreach (var name in setVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        try
        {
            await StopHost();
        }
        finally
        {
            HttpClient?.Dispose();
            SourceStore?.Dispose();

            try
            {
                // Every source database holds the persister's indexes, and the embedded server runs out of file handles if they pile up.
                if (Source.PrimaryDatabase is not null)
                {
                    await MigrationSourceServer.DeleteDatabases(Source.PrimaryDatabase, Source.ThroughputDatabase);
                }
            }
            finally
            {
                if (targetServices is not null)
                {
                    await targetServices.DisposeAsync();
                }

                await StorageConfiguration.Cleanup();
            }
        }
    }

    protected void SetSourceVariable(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        setVariables.Add(name);
    }

    protected async Task SeedSource(string database, params (string Id, object Document)[] documents)
    {
        using var session = SourceStore.OpenAsyncSession(database);

        foreach (var (id, document) in documents)
        {
            await session.StoreAsync(document, id);
        }

        await session.SaveChangesAsync();
    }

    protected Task SeedSource(params (string Id, object Document)[] documents) =>
        SeedSource(Source.PrimaryDatabase, documents);

    protected ILicensingDataStore TargetLicensingDataStore => targetServices.GetRequiredService<ILicensingDataStore>();

    protected async Task SeedThroughputSource(Endpoint endpoint)
    {
        var documentId = $"{endpoint.Id.Name}/{endpoint.Id.ThroughputSource}";

        var document = new
        {
            Id = documentId,
            EndpointId = new { endpoint.Id.Name, endpoint.Id.ThroughputSource },
            endpoint.SanitizedName,
            EndpointIndicators = endpoint.EndpointIndicators ?? [],
            UserIndicator = endpoint.UserIndicator ?? string.Empty,
            Scope = endpoint.Scope ?? string.Empty,
            endpoint.CreatedDate
        };

        using var session = SourceStore.OpenAsyncSession(Source.ThroughputDatabase);
        await session.StoreAsync(document, documentId);
        session.Advanced.GetMetadataFor(document)["@collection"] = "EndpointDocuments";
        await session.SaveChangesAsync();
    }

    protected async Task SeedThroughputTimeSeries(string documentId, DateOnly day, long count)
    {
        using var session = SourceStore.OpenAsyncSession(Source.ThroughputDatabase);
        session.IncrementalTimeSeriesFor(documentId, ThroughputTimeSeriesName)
            .Increment(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), count);
        await session.SaveChangesAsync();
    }

    protected void BrokerReports(string queue, DateOnly day, long count) => brokerQuery.Stage(queue, day, count);

    protected IReadOnlyList<(string Queue, DateOnly StartDate)> BrokerRequests => brokerQuery.Requests;

    protected Task WaitForCollectorPass() =>
        WaitUntil(() => Task.FromResult(brokerQuery.CompletedPasses > 0), "the broker throughput collector completed a pass");

    // The product adds the broker collector only when a query is registered before AddServiceControl, and customize runs after it.
    protected void CollectFromTheBrokerImmediately(IServiceCollection services)
    {
        services.AddSingleton<IBrokerThroughputQuery>(brokerQuery);
        services.AddHostedService(provider => new BrokerThroughputCollectorHostedService(
            provider.GetRequiredService<ILogger<BrokerThroughputCollectorHostedService>>(),
            brokerQuery,
            provider.GetRequiredService<ThroughputSettings>(),
            provider.GetRequiredService<ILicensingDataStore>(),
            provider.GetRequiredService<TimeProvider>())
        {
            DelayStart = TimeSpan.Zero
        });
    }

    protected Task SeedThroughputReportMasks(IReadOnlyList<string> maskedStrings) =>
        SeedSource(Source.ThroughputDatabase, ("ReportMasks", new { MaskedStrings = maskedStrings.ToList() }));

    protected Task SeedThroughputLicensedEndpointDetails(LicensedEndpointDetails details) =>
        SeedSource(Source.ThroughputDatabase, ("LicensedEndpointDetails", details));

    protected Task SeedSourceMessageRedirects(params MessageRedirect[] redirects) =>
        SeedSource(("messageredirects", new
        {
            Redirects = redirects.Select(redirect => new { redirect.FromPhysicalAddress, redirect.ToPhysicalAddress, LastModifiedTicks = redirect.LastModified.Ticks }).ToList()
        }));

    // Stores the type as the string MessageTypeConverter writes, because that is what the persister reads.
    protected Task SeedSourceSubscriptions(params SubscriptionRow[] subscriptions) =>
        SeedSource(("Subscriptions/All", new
        {
            All = subscriptions
                .GroupBy(subscription => new MessageType(subscription.MessageType, subscription.Version).ToString())
                .ToDictionary(group => group.Key, group => new
                {
                    Id = group.Key,
                    MessageType = group.Key,
                    Subscribers = group.Select(subscription => new { subscription.TransportAddress, subscription.Endpoint }).ToList()
                })
        }));

    // Version 6.19 and earlier stored this document in the NotificationsSettings collection.
    protected async Task SeedSourceNotificationSettings(EmailNotifications emailNotifications, string collection = "NotificationsSettingsDocuments")
    {
        var document = new { Email = emailNotifications };

        using var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase);
        await session.StoreAsync(document, "NotificationsSettings/All");
        session.Advanced.GetMetadataFor(document)["@collection"] = collection;
        await session.SaveChangesAsync();
    }

    protected Task SeedSourceTrialEndDate(DateOnly endDate) =>
        SeedSource(("metadata/trialinformation", new TrialMetadata { TrialEndDate = endDate }));

    protected Task SeedSourceRetryHistory(RetryHistory history) =>
        SeedSource(("RetryOperations/History", history));

    // The patch the RavenDB persister writes a claim with, retyped because this project cannot reference it, so the claim has no collection.
    protected async Task SeedSourceRetryClaim(string uniqueMessageId)
    {
        var createIfMissing = new PatchRequest
        {
            Script = "this.FailedMessageId = args.MessageId; this.RetryBatchId = args.BatchDocumentId",
            Values = { ["MessageId"] = $"FailedMessages/{uniqueMessageId}", ["BatchDocumentId"] = "RetryBatches/forwarded" }
        };

        using var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase);
        session.Advanced.Defer(new PatchCommandData($"FailedMessageRetries/{uniqueMessageId}", null, new PatchRequest { Script = "" }, createIfMissing));
        await session.SaveChangesAsync();
    }

    protected Task SeedSourceWithBody(FailedMessage document, byte[] body, string contentType) =>
        SeedSourceWithBodies((document, body, contentType));

    protected async Task SeedSourceWithBodies(params (FailedMessage Document, byte[] Body, string ContentType)[] messages)
    {
        using (var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase))
        {
            foreach (var (document, _, _) in messages)
            {
                await session.StoreAsync(document, $"FailedMessages/{document.UniqueMessageId}");
            }

            await session.SaveChangesAsync();
        }

        using (var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase))
        {
            foreach (var (document, body, contentType) in messages)
            {
                // "body" is the attachment name the RavenDB persister reads, retyped because this project cannot reference that persister.
                session.Advanced.Attachments.Store($"FailedMessages/{document.UniqueMessageId}", "body", new MemoryStream(body), contentType);
            }

            await session.SaveChangesAsync();
        }
    }

    protected Task SeedSourceEndpointSettings(params (string Name, bool TrackInstances)[] settings) =>
        SeedSource([.. settings.Select(setting => ($"EndpointSettings/{DeterministicGuid.MakeId(setting.Name)}", (object)new EndpointSettings { Name = setting.Name, TrackInstances = setting.TrackInstances }))]);

    // The target copies an endpoint setting only when that endpoint is known, so seed the endpoint too.
    protected Task SeedSourceKnownEndpoints(params string[] names) =>
        SeedSource([.. names
            .Select(name => new KnownEndpoint { EndpointDetails = new EndpointDetails { Name = name, HostId = Guid.NewGuid(), Host = "HOST01" } })
            .Select(endpoint => ($"KnownEndpoints/{endpoint.EndpointDetails.GetDeterministicId()}", (object)endpoint))]);

    // A whole second in UTC, because PostgreSQL refuses an unspecified kind and keeps only microseconds.
    protected static readonly DateTime SeededReportedAt = new(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc);

    // Written out by shape, because the RavenDB persister's CustomCheck type is in an assembly this project does not reference.
    protected async Task SeedSourceCustomCheck(
        EndpointDetails endpoint, string customCheckId, string category = "Ping", bool failed = false, string reason = null)
    {
        var detail = new CustomCheckDetail
        {
            OriginatingEndpoint = endpoint,
            CustomCheckId = customCheckId,
            Category = category,
            ReportedAt = SeededReportedAt,
            HasFailed = failed,
            FailureReason = reason
        };

        var documentId = $"CustomChecks/{detail.GetDeterministicId()}";
        var document = new
        {
            Id = documentId,
            detail.CustomCheckId,
            detail.Category,
            // The integer, so the document reads back the same whether or not the seeding store saves enums as integers.
            Status = (int)(failed ? Status.Fail : Status.Pass),
            detail.ReportedAt,
            FailureReason = reason,
            OriginatingEndpoint = endpoint
        };

        using var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase);
        await session.StoreAsync(document, documentId);
        session.Advanced.GetMetadataFor(document)["@collection"] = "CustomChecks";
        await session.SaveChangesAsync();
    }

    protected Task<IMigrationSource> OpenSource(CancellationToken cancellationToken = default) =>
        PersistenceFactory.OpenMigrationSource(Settings, cancellationToken);

    static IReadOnlyCollection<string> sourceSupportedCategoryIds;
    static Assembly sourcePersisterAssembly;

    async Task<Assembly> SourcePersisterAssembly()
    {
        if (sourcePersisterAssembly is null)
        {
            await using var source = PersistenceFactory.CreateMigrationSource(Settings);
            sourcePersisterAssembly = source.GetType().Assembly;
        }

        return sourcePersisterAssembly;
    }

    // SupportedCategoryIds answers before Open and cannot change across it, so one source built once for the
    // whole run answers it for every test instead of loading the persister assembly again per test.
    protected async Task<IReadOnlyCollection<string>> SourceSupportedCategoryIds()
    {
        if (sourceSupportedCategoryIds is null)
        {
            await using var source = PersistenceFactory.CreateMigrationSource(Settings);
            sourceSupportedCategoryIds = source.SupportedCategoryIds;
        }

        return sourceSupportedCategoryIds;
    }


    // No build carries the whole migration until its last phase ships, so without this marker every copy is refused.
    protected static Action<WebApplicationBuilder> AllowingAnUnreleasedMigration(Action<WebApplicationBuilder> customize = null) =>
        builder =>
        {
            builder.Services.AddSingleton<AllowUnreleasedMigration>();
            customize?.Invoke(builder);
        };

    protected async Task MigrateThenRunHost(Action<WebApplicationBuilder> customize = null)
    {
        await StopHost();
        await ExpectExitCode(MigrateCommand.Run(Settings, AllowingAnUnreleasedMigration(customize)));
        await RunHostUntilTheApiAnswers(customize);
    }

    // Stands in for ServicePulse starting an optional category with no window, which the host copies once it opens.
    protected Task StartOptionalCategory(string categoryId) => SeedCheckpoint(categoryId, MigrationCategoryState.NotStarted);

    protected Task WaitUntilEveryOptionalCategoryIsFinished(params string[] except) =>
        WaitUntil(
            async () =>
            {
                foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional && !except.Contains(category.Id)))
                {
                    if (await ReadCheckpoint(category.Id) is not { } row || !row.State.IsFinished())
                    {
                        return false;
                    }
                }

                return true;
            },
            "the background copy finished every optional category",
            TimeSpan.FromMinutes(2));

    protected static async Task ExpectExitCode(Task<int> migration) =>
        Assert.That(await migration, Is.Zero, "the exit code of --start-data-migration, which its verify step sets");

    protected async Task RunHostUntilTheApiAnswers(Action<WebApplicationBuilder> customize = null)
    {
        await StopHost();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hostCancellation = new CancellationTokenSource();
        runningHost = RunCommand.Run(Settings, AllowingAnUnreleasedMigration(SignallingOnceStarted(started, customize)), hostCancellation.Token);

        await WaitForEndpointSettingsResponse(TimeSpan.FromMinutes(2));

        // The API answers before StartedAsync runs, and a stop before StartedAsync finishes cancels the start, which RunCommand rightly treats as a failure.
        await await Task.WhenAny(started.Task, runningHost).WaitAsync(TimeSpan.FromMinutes(1));
    }

    // ApplicationStarted fires only after every hosted service's StartedAsync, which is where the marker is written.
    protected Action<WebApplicationBuilder> SignallingOnceStarted(TaskCompletionSource started, Action<WebApplicationBuilder> customize) =>
        builder =>
        {
            builder.Services.AddHostedService(provider =>
            {
                hostServices = provider;
                return new SignalWhenStarted(provider.GetRequiredService<IHostApplicationLifetime>(), started);
            });
            customize?.Invoke(builder);
        };

    // Stands in for the API that starts an optional category, which wakes the copier after writing the row.
    protected void WakeOptionalCategoryCopier() => hostServices.GetRequiredService<OptionalCategoryCopier>().Wake();

    sealed class SignalWhenStarted(IHostApplicationLifetime lifetime, TaskCompletionSource started) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            lifetime.ApplicationStarted.Register(() => started.TrySetResult());
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    protected Settings MigrationSettings(Action<Settings> customize = null)
    {
        customize?.Invoke(Settings);
        return Settings;
    }

    protected async Task RunRequiredCopy(
        Action<IServiceCollection> customize = null,
        CancellationToken cancellationToken = default)
    {
        await MigrateThenRunHost(builder => customize?.Invoke(builder.Services));

        var copyable = MigrationStartup.CopyableCategoryIds(await SourceSupportedCategoryIds(), Target.SupportedCategoryIds);

        var copied = MigrationCategoryRegistry.All
            .Where(category => category.Kind == MigrationCategoryKind.Required && copyable.Contains(category.Id))
            .Select(category => category.Id)
            .ToArray();

        await WaitUntil(
            async () => (await targetCheckpointStore.ReadAll(cancellationToken))
                .Count(checkpoint => copied.Contains(checkpoint.CategoryId) && checkpoint.State.IsFinished()) == copied.Length,
            "the required copy finished");
    }

    protected async Task<IReadOnlyList<EndpointSettings>> WaitForEndpointSettingsResponse(TimeSpan timeout)
    {
        IReadOnlyList<EndpointSettings> settings = null;

        await WaitUntil(async () =>
        {
            // A host that refused to start surfaces its own exception here instead of waiting out the timeout.
            if (runningHost is { IsFaulted: true })
            {
                await runningHost;
            }

            try
            {
                settings = await GetEndpointSettings();
                return true;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }, $"GET {EndpointSettingsUrl} answered", timeout);

        return settings;
    }

    protected async Task<IReadOnlyList<EndpointSettings>> GetEndpointSettings() =>
        await HttpClient.GetFromJsonAsync<List<EndpointSettings>>(EndpointSettingsUrl, SerializerOptions.Default);

    async Task StopHost()
    {
        if (runningHost is null)
        {
            return;
        }

        await hostCancellation.CancelAsync();
        await runningHost;
        hostCancellation.Dispose();
        runningHost = null;
    }

    // Copied from PersistenceTestBase.WaitUntil, which this project cannot compile.
    protected static async Task WaitUntil(Func<Task<bool>> conditionChecker, string condition, TimeSpan timeout = default)
    {
        timeout = timeout == default ? TimeSpan.FromSeconds(10) : timeout;

        var start = DateTime.UtcNow;

        while (DateTime.UtcNow - start < timeout)
        {
            if (await conditionChecker())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        throw new Exception($"{condition} has not been meet in defined timespan: {timeout})");
    }

    SyncPassCountingLogger syncPasses;

    protected void CountSyncPasses(IServiceCollection services)
    {
        syncPasses = null;
        services.AddSingleton<ILogger<HeartbeatEndpointSettingsSyncHostedService>>(provider =>
            syncPasses = new SyncPassCountingLogger(provider.GetRequiredService<ILoggerFactory>().CreateLogger<HeartbeatEndpointSettingsSyncHostedService>()));
    }

    protected async Task WaitForSyncPass(FakeTimeProvider time)
    {
        await WaitUntil(() => Task.FromResult(syncPasses?.Started >= 1), "the heartbeat settings sync started a pass");

        time.Advance(TimeSpan.FromHours(6) + TimeSpan.FromSeconds(1));

        await WaitUntil(() => Task.FromResult(syncPasses.Started >= 2), "the heartbeat settings sync finished its pass and reached its next tick");
    }

    sealed class SyncPassCountingLogger(ILogger inner) : ILogger<HeartbeatEndpointSettingsSyncHostedService>
    {
        int started;

        public int Started => started;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (state is IReadOnlyList<KeyValuePair<string, object>> values
                && values.Any(value => value.Key == "{OriginalFormat}" && Equals(value.Value, "Performing sync for {ServiceName}")))
            {
                Interlocked.Increment(ref started);
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    protected IEndpointSettingsStore EndpointSettingsStore => targetServices.GetRequiredService<IEndpointSettingsStore>();
    protected IEventLogDataStore EventLogDataStore => targetServices.GetRequiredService<IEventLogDataStore>();
    protected IMigrationTargetReadiness TargetReadiness => targetServices.GetRequiredService<IMigrationTargetReadiness>();
    protected IMigrationCheckpointStore CheckpointStore => targetServices.GetRequiredService<IMigrationCheckpointStore>();
    protected IRetryBatchStore RetryBatchStore => targetServices.GetRequiredService<IRetryBatchStore>();
    protected IRetryStagingStore RetryStagingStore => targetServices.GetRequiredService<IRetryStagingStore>();
    protected IFailedMessageRetryDataStore FailedMessageRetryDataStore => targetServices.GetRequiredService<IFailedMessageRetryDataStore>();
    protected IMessageRedirectsDataStore MessageRedirectsDataStore => targetServices.GetRequiredService<IMessageRedirectsDataStore>();
    protected INotificationsDataStore NotificationsStore => targetServices.GetRequiredService<INotificationsDataStore>();
    protected ITrialLicenseDataProvider TrialLicenseDataProvider => targetServices.GetRequiredService<ITrialLicenseDataProvider>();
    protected IRetryHistoryDataStore RetryHistoryStore => targetServices.GetRequiredService<IRetryHistoryDataStore>();
    protected ExternalIntegrationRequestsDataStore ExternalIntegrationStore => targetServices.GetRequiredService<ExternalIntegrationRequestsDataStore>();
    protected ICustomChecksDataStore CustomChecks => targetServices.GetRequiredService<ICustomChecksDataStore>();
    protected IFailedErrorImportDataStore FailedImportStore => targetServices.GetRequiredService<IFailedErrorImportDataStore>();
    // Resolved from the target services, whose hosted sweeper never starts, so a test decides when a sweep runs.
    protected async Task RunRetentionSweep()
    {
        var attempt = await TryRetentionSweep();
        Assert.That(attempt.Outcome, Is.EqualTo(RetentionSweepStatus.Started));
        var sweeper = targetServices.GetRequiredService<IRetentionSweeper>();
        await WaitUntil(() => Task.FromResult(!sweeper.GetStatus().IsRunning), "the retention sweep finished", TimeSpan.FromMinutes(1));
        Assert.That(sweeper.GetStatus().LastOutcome, Is.EqualTo(RetentionSweepOutcome.Succeeded));
    }

    // Retention does not delete while a migration category is unfinished, so a test that sweeps then asks for this.
    protected Task<ManualSweepAttempt> TryRetentionSweep() =>
        targetServices.GetRequiredService<IRetentionSweeper>().TryStartManualSweep(null, null);

    sealed class UnstartedApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    protected IGroupsDataStore GroupsStore => targetServices.GetRequiredService<IGroupsDataStore>();

    // Built by hand, because its DI constructor needs NServiceBus settings the target services do not have.
    // A zero cache duration makes every read go to the table.
    protected ISubscriptionStorage SubscriptionStorage =>
        new SubscriptionStorage(targetServices.GetRequiredService<IServiceScopeFactory>(), "Particular.ServiceControl", "Particular.ServiceControl", [], TimeSpan.Zero, TimeProvider.System);

    protected async Task<MigrationWriteResult> CopyCategory(string categoryId, CancellationToken cancellationToken = default)
    {
        var category = MigrationCategoryRegistry.Find(categoryId) ?? throw new ArgumentException($"'{categoryId}' is not a migration category.", nameof(categoryId));
        var before = await targetCheckpointStore.Read(categoryId, cancellationToken);
        var target = new RecordingMigrationTarget(Target);
        var options = new MigrationEngineOptions(Persistence.DataMigration.MigrationSettings.DefaultHaltThresholdPercent, Persistence.DataMigration.MigrationSettings.DefaultHaltThresholdMinimum) { BodyRetryBackoff = TimeSpan.Zero };

        await using var source = await OpenSource(cancellationToken);
        var engine = new MigrationEngine(source, target, targetCheckpointStore, TimeProvider.System, options, NullLogger<MigrationEngine>.Instance);

        var after = await engine.RunCategoryAsync(category, cancellationToken);

        // Both reached the end of the source, so a test can assert a Failed category's skips as well as a Done one's.
        if (after.State is not (MigrationCategoryState.Complete or MigrationCategoryState.CompleteWithErrors))
        {
            throw new InvalidOperationException($"Copying '{categoryId}' ended {after.State}: {after.LastError}");
        }

        return new MigrationWriteResult(
            after,
            (int)(after.CopiedCount - (before?.CopiedCount ?? 0)),
            (int)(after.SkippedCount - (before?.SkippedCount ?? 0)),
            target.SkippedRows,
            (int)(after.AlreadyPresentCount - (before?.AlreadyPresentCount ?? 0)));
    }


    // Makes the target look like a database a migration has touched, which is the only state the host-opened marker is stamped in.
    protected Task SeedCheckpoint(string categoryId, MigrationCategoryState state = MigrationCategoryState.Complete) =>
        SeedCheckpoint(new MigrationCheckpoint(categoryId, state, null, 0, 0, null, null, null, null, null, null));

    protected async Task SeedCheckpoint(MigrationCheckpoint checkpoint)
    {
        await using var scope = targetServices.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ServiceControlDbContext>();

        var existing = await targetCheckpointStore.Read(checkpoint.CategoryId);
        await dbContext.UpsertCheckpoint(checkpoint with
        {
            Version = existing?.Version ?? 0
        });
    }

    protected async Task SeedRequiredCategoriesComplete(string except = null)
    {
        foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Required && category.Id != except))
        {
            await SeedCheckpoint(category.Id);
        }
    }

    protected async Task DeleteCheckpoint(string categoryId)
    {
        await using var scope = targetServices.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ServiceControlDbContext>();

        await dbContext.MigrationCheckpoints.Where(checkpoint => checkpoint.CategoryId == categoryId).ExecuteDeleteAsync();
    }

    protected async Task<T> QueryTarget<T>(Func<ServiceControlDbContext, Task<T>> query)
    {
        using var scope = targetServices.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ServiceControlDbContext>();

        return await query(dbContext);
    }

    protected async Task<FailedMessageEntity> GetFailedMessage(Guid uniqueMessageId)
    {
        var row = await QueryTarget(dbContext => dbContext.FailedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.UniqueMessageId == uniqueMessageId));

        Assert.That(row, Is.Not.Null, $"No failed message row for {uniqueMessageId}");

        return row;
    }

    protected Task<FailedMessageEntity> FindFailedMessage(Guid uniqueMessageId) =>
        QueryTarget(dbContext => dbContext.FailedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.UniqueMessageId == uniqueMessageId));

    protected EFPersisterSettings EFSettings => targetServices.GetRequiredService<EFPersisterSettings>();

    protected IFailedMessageQueryDataStore FailedMessageQueryStore => targetServices.GetRequiredService<IFailedMessageQueryDataStore>();

    protected IBodyStorage BodyStorage => targetServices.GetRequiredService<IBodyStorage>();

    protected Task<MigrationCheckpoint> ReadCheckpoint(string categoryId) => CheckpointStore.Read(categoryId);

    protected Task<string> ReadSetting(string key) =>
        QueryTarget(dbContext => dbContext.Settings.AsNoTracking()
            .Where(setting => setting.Key == key)
            .Select(setting => setting.Value)
            .SingleOrDefaultAsync());

    sealed class RecordingMigrationTarget(IMigrationTarget inner) : IMigrationTarget
    {
        public List<MigrationSkippedRow> SkippedRows { get; } = [];

        public Task Open(CancellationToken cancellationToken = default) => inner.Open(cancellationToken);

        public Task<int> BatchSizeFor(MigrationCategory category, CancellationToken cancellationToken = default) => inner.BatchSizeFor(category, cancellationToken);

        public async Task<MigrationWriteResult> Write(MigrationCategory category, MigrationBatch batch, MigrationCheckpoint checkpointToExtend, CancellationToken cancellationToken = default)
        {
            var result = await inner.Write(category, batch, checkpointToExtend, cancellationToken);
            SkippedRows.AddRange(result.SkippedRows);
            return result;
        }

        public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default) => inner.Count(category, cancellationToken);

        public Task<MigrationCheckpoint> ResetForRetry(MigrationCheckpoint reset, CancellationToken cancellationToken = default) => inner.ResetForRetry(reset, cancellationToken);

        public IReadOnlyCollection<string> SupportedCategoryIds => inner.SupportedCategoryIds;

        public IReadOnlyDictionary<string, Type> DocumentTypes => inner.DocumentTypes;
    }
}
