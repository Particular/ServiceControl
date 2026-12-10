// ReSharper disable once CheckNamespace
namespace ServiceControl.Persistence.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EFCore.SqlServer;
using MessageFailures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ServiceControl.Persistence.EFCore.Abstractions;
using ServiceControl.Persistence.EFCore.Infrastructure;
using ServiceControl.Persistence.EFCore.SqlServer.DataMigration;

public partial class PersistenceTestsContext : IPersistenceTestsContext, IAsyncDisposable
{
    IHost host;
    string connectionString;
    string schema;
    string bodyStoragePath;

    public void AdvanceClock(TimeSpan by) => FakeTime.Advance(by);

    public DateTime UtcNow => FakeTime.GetUtcNow().UtcDateTime;

    public async Task Setup(IHostApplicationBuilder hostBuilder)
    {
        schema = $"sc_test_{Guid.NewGuid():n}";
        connectionString = await SqlServerSharedContainer.GetConnectionStringAsync();
        await TestSchema.Create(connectionString, schema);

        bodyStoragePath = Directory.CreateTempSubdirectory("sc_test_bodies_").FullName;

        PersistenceSettings = new SqlServerPersisterSettings
        {
            ConnectionString = connectionString,
            Schema = schema,
            BodyStorage = new FileSystemBodyStorageSettings { StoragePath = bodyStoragePath },
            ErrorRetentionPeriod = DefaultRetentionPeriod,
            EventsRetentionPeriod = DefaultRetentionPeriod
        };

        var persistence = new SqlServerPersistenceConfiguration().Create(PersistenceSettings);

        persistence.AddPersistence(hostBuilder.Services);
        new SqlServerMigrationTargetRegistration().AddMigrationTarget(hostBuilder.Services);
        persistence.AddInstaller(hostBuilder.Services);

        hostBuilder.Services.AddSingleton<TimeProvider>(FakeTime);
    }

    public async Task InstallSchema(IHost host)
    {
        this.host = host;

        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDatabaseMigrator>().ApplyMigrations();
    }

    public Task PostSetup(IHost host) => Task.CompletedTask;

    public async Task TearDown()
    {
        DeleteBodyStorage();

        if (!TestSchema.SkipCleanup)
        {
            await TestSchema.Drop(connectionString, schema);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (TestSchema.SkipCleanup && connectionString != null)
        {
            await TestSchema.Drop(connectionString, schema);
        }
    }

    // Drain every insert-only reconciler so that ingested data is visible to the data stores,
    // without waiting for the reconciler background services' timers.
    public async Task CompleteDatabaseOperation()
    {
        foreach (var reconciler in host.Services.GetServices<IHostedService>().OfType<InsertOnlyTableReconciler>())
        {
            await reconciler.ReconcileNow();
        }
    }

    public PersistenceSettings PersistenceSettings { get; set; }

    /// <summary>
    /// Adds an EF Core interceptor to the persistence's own DbContext registration.
    /// </summary>
    public void InterceptDatabaseCommands(IServiceCollection services, IInterceptor interceptor) =>
        services.ConfigureDbContext<SqlServerServiceControlDbContext>(options => options.AddInterceptors(interceptor));

    /// <summary>
    /// SQL that makes the server sleep, to prepend to a query that has to still be running when a deadline fires.
    /// </summary>
    public string SqlToDelayFor(TimeSpan delay) => $"WAITFOR DELAY '{delay:hh\\:mm\\:ss}';";

    public string GenerateFailedMessageRecordId(string messageId) => messageId;

    public Task InsertFailedMessages(params FailedMessage[] messages) => InsertFailedMessagesDirect(host.Services, messages);

    void DeleteBodyStorage()
    {
        try
        {
            Directory.Delete(bodyStoragePath, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}