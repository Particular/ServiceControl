#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Configuration;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Infrastructure.DomainEvents;
using ServiceControl.Migration;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;
using ServiceControl.UnitTests.Operations;

/// <summary>
/// A MigrationApi over the in-memory fakes, with the categories the source can read under the test's control.
/// Without a store the container is what a RavenDB primary registers: nothing the migration needs.
/// </summary>
sealed class MigrationApiHarness : IDisposable
{
    public static readonly DateTime Start = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);

    public MigrationApiHarness(bool withStore = true, IReadOnlyCollection<string>? sourceSupports = null, IDomainEvents? domainEvents = null, DateTime? start = null)
    {
        Clock = new FakeTimeProvider(new DateTimeOffset(start ?? Start));
        Readiness = new InMemoryMigrationTargetReadiness(Clock);
        Coordinator = new MigrationCopierCoordinator(Clock);
        Events = new FakeDomainEvents();

        var services = new ServiceCollection();
        if (withStore)
        {
            var hookedStore = new HookedStore(this);
            services
                .AddSingleton<IMigrationCheckpointStore>(hookedStore)
                .AddSingleton<IMigrationTargetReadiness>(new HookedReadiness(this))
                .AddSingleton<IMigrationTarget>(new InMemoryMigrationTarget(hookedStore));
        }

        Services = services.BuildServiceProvider();
        Api = new MigrationApi(Services, Settings, new SourceFactory(this, sourceSupports ?? [.. MigrationCategoryRegistry.All.Select(category => category.Id)]), Coordinator, domainEvents ?? Events, Clock, NullLogger<MigrationApi>.Instance);
    }

    /// <summary>
    /// The rows. Seeding through this store skips <see cref="BeforeUpsert" />, which only the API's saves run through.
    /// </summary>
    public InMemoryMigrationCheckpointStore Store { get; } = new();

    /// <summary>
    /// Runs before every save the API makes, with the row it is saving, so a test can make the save throw, or commit it
    /// first and then throw, as a save whose acknowledgement was lost does.
    /// </summary>
    public Func<MigrationCheckpoint, Task>? BeforeUpsert { get; set; }

    public int UpsertsByTheApi { get; private set; }

    /// <summary>
    /// What the source estimates for a category, by id. A category without an entry has no cheap count, so its estimate is null.
    /// </summary>
    public Dictionary<string, long> Estimates { get; } = [];

    /// <summary>The category and copies-from date of every estimate the API asked the source for, in order.</summary>
    public List<(string CategoryId, DateTime? CopiesFrom)> EstimateCalls { get; } = [];

    /// <summary>How many times the API opened the source.</summary>
    public int SourceOpens { get; set; }

    /// <summary>
    /// Runs after the API records or clears the cancel marker, so a test can cancel the request once the marker
    /// has taken effect, as a client that disconnects then does.
    /// </summary>
    public Action? AfterMarkerWrite { get; set; }

    /// <summary>The markers. Seeding them here skips <see cref="AfterMarkerWrite" />.</summary>
    public InMemoryMigrationTargetReadiness Readiness { get; }

    public MigrationCopierCoordinator Coordinator { get; }

    public FakeDomainEvents Events { get; }

    public FakeTimeProvider Clock { get; }

    public ServiceProvider Services { get; }

    public MigrationApi Api { get; }

    public DateTime Now => Clock.GetUtcNow().UtcDateTime;

    public Task<MigrationCheckpoint> Seed(string categoryId, MigrationCategoryState state, string? lastError = null) =>
        Store.Upsert(new MigrationCheckpoint(categoryId, state, null, 0, 0, null, null, null, null, null, lastError));

    /// <summary>
    /// Seeds the row a start writes for an optional category, then moves it to <paramref name="state" />.
    /// </summary>
    public Task<MigrationCheckpoint> SeedStarted(string categoryId, MigrationCategoryState state, DateTime? copiesFrom = null, string? lastError = null) =>
        Store.Upsert(MigrationOperatorCommands.StartRow(categoryId, Now, copiesFrom) with { State = state, LastError = lastError });

    /// <summary>
    /// Seeds an Abandoned row for every optional category but the ones named, so the copy can finish without them.
    /// </summary>
    public async Task AbandonOptionalCategoriesExcept(params string[] categoryIds)
    {
        foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Optional && !categoryIds.Contains(category.Id)))
        {
            await Store.Upsert(MigrationOperatorCommands.AbandonedRow(category.Id, Now));
        }
    }

    public async Task SeedRequiredDone()
    {
        foreach (var category in MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Required))
        {
            await Seed(category.Id, MigrationCategoryState.Complete);
        }
    }

    public static Settings Settings => new(transportType: "LearningTransport", storageType: "SQLServer", errorRetentionPeriod: TimeSpan.FromDays(10));

    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    public static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.Add(Patience);
        while (!condition())
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the condition never held");
            await Task.Delay(10);
        }
    }

    public void Dispose()
    {
        Coordinator.Dispose();
        Services.Dispose();
    }

    sealed class HookedStore(MigrationApiHarness harness) : IMigrationCheckpointStore
    {
        public Task<IReadOnlyList<MigrationCheckpoint>> ReadAll(CancellationToken cancellationToken = default) => harness.Store.ReadAll(cancellationToken);

        public Task<MigrationCheckpoint?> Read(string categoryId, CancellationToken cancellationToken = default) => harness.Store.Read(categoryId, cancellationToken);

        public async Task<MigrationCheckpoint> Upsert(MigrationCheckpoint checkpoint, CancellationToken cancellationToken = default)
        {
            harness.UpsertsByTheApi++;

            if (harness.BeforeUpsert is { } hook)
            {
                await hook(checkpoint);
            }

            return await harness.Store.Upsert(checkpoint, cancellationToken);
        }
    }

    sealed class HookedReadiness(MigrationApiHarness harness) : IMigrationTargetReadiness
    {
        public IReadOnlyList<IMigrationStartupCheck> ContributedChecks() => harness.Readiness.ContributedChecks();

        public IReadOnlyList<MigrationSettingValue> Configuration => harness.Readiness.Configuration;

        public Task RecordHostOpened(CancellationToken cancellationToken = default) => harness.Readiness.RecordHostOpened(cancellationToken);

        public Task<bool> HasHostOpened(CancellationToken cancellationToken = default) => harness.Readiness.HasHostOpened(cancellationToken);

        public Task<DateTime?> HostOpenedAt(CancellationToken cancellationToken = default) => harness.Readiness.HostOpenedAt(cancellationToken);

        public Task<DateTime?> CancelRequestedAt(CancellationToken cancellationToken = default) => harness.Readiness.CancelRequestedAt(cancellationToken);

        public Task RecordCancelRequested(CancellationToken cancellationToken = default) => Written(harness.Readiness.RecordCancelRequested(cancellationToken));

        public Task ClearCancelRequested(CancellationToken cancellationToken = default) => Written(harness.Readiness.ClearCancelRequested(cancellationToken));

        public Task<DateTime?> AcknowledgedAt(CancellationToken cancellationToken = default) => harness.Readiness.AcknowledgedAt(cancellationToken);

        public Task RecordAcknowledged(CancellationToken cancellationToken = default) => Written(harness.Readiness.RecordAcknowledged(cancellationToken));

        async Task Written(Task write)
        {
            await write;
            harness.AfterMarkerWrite?.Invoke();
        }
    }

    sealed class SourceFactory(MigrationApiHarness harness, IReadOnlyCollection<string> supportedCategoryIds) : IMigrationSourceFactory
    {
        public IMigrationSource CreateSource(SettingsRootNamespace settingsRoot) => new SupportedIdsOnlySource(harness, supportedCategoryIds);
    }

    /// <summary>
    /// Answers the questions the API asks: the supported ids before Open, and the estimate an action takes after it. It refuses everything else, so a test fails loudly if the API ever reads the source.
    /// </summary>
    sealed class SupportedIdsOnlySource(MigrationApiHarness harness, IReadOnlyCollection<string> supportedCategoryIds) : IMigrationSource
    {
        public IReadOnlyCollection<string> SupportedCategoryIds => supportedCategoryIds;

        public IReadOnlyDictionary<string, Type> DocumentTypes => supportedCategoryIds.ToDictionary(id => id, _ => typeof(object));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task Open(CancellationToken cancellationToken = default)
        {
            harness.SourceOpens++;
            return Task.CompletedTask;
        }

        public IReadOnlyList<IMigrationStartupCheck> ContributedChecks(MigrationCategoryKind copying) => throw new NotSupportedException("The status API must not open the source.");

        public IReadOnlyList<MigrationSettingValue> Configuration => throw new NotSupportedException("The status API must not open the source.");

        public Task<string> Version(CancellationToken cancellationToken = default) => throw new NotSupportedException("The status API must not open the source.");

        public Task<long> Count(MigrationCategory category, CancellationToken cancellationToken = default) => throw new NotSupportedException("The status API must not open the source.");

        public IAsyncEnumerable<MigrationBatch> Read(MigrationCategory category, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) => throw new NotSupportedException("The status API must not open the source.");

        public IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationCategory category, MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default) => throw new NotSupportedException("The status API must not open the source.");

        public Task<long?> EstimateCount(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken = default)
        {
            harness.EstimateCalls.Add((category.Id, copiesFrom));
            return Task.FromResult(harness.Estimates.TryGetValue(category.Id, out var total) ? total : (long?)null);
        }

        public Task<MigrationBody?> ReadBody(MigrationCategory category, string sourceId, CancellationToken cancellationToken = default) => throw new NotSupportedException("The status API must not open the source.");
    }
}
