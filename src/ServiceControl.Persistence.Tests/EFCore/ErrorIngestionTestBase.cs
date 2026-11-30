namespace ServiceControl.Persistence.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.Abstractions;
using ServiceControl.Persistence.EFCore.DbContexts;
using ServiceControl.Persistence.EFCore.Entities;
using ServiceControl.Persistence.EFCore.Infrastructure;

abstract class ErrorIngestionTestBase : IngestionTestBase
{
    protected ErrorIngestionTestBase() =>
        RegisterServices = services => services.AddSingleton<IBodyStoragePersistence>(RecordedBodies);

    protected InMemoryBodyStoragePersistence RecordedBodies { get; } = new();

    protected EFPersisterSettings EFSettings => (EFPersisterSettings)PersistenceSettings;

    protected async Task<FailedMessageEntity> GetFailedMessage(Guid uniqueMessageId)
    {
        var row = await Query(dbContext => dbContext.FailedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.UniqueMessageId == uniqueMessageId));

        Assert.That(row, Is.Not.Null, $"No failed message row for {uniqueMessageId}");

        return row;
    }

    protected Task<FailedMessageEntity> FindFailedMessage(Guid uniqueMessageId) =>
        Query(dbContext => dbContext.FailedMessages.AsNoTracking().SingleOrDefaultAsync(m => m.UniqueMessageId == uniqueMessageId));

    protected Task<GroupCommentEntity> FindGroupComment(string groupId) =>
        Query(dbContext => dbContext.GroupComments.AsNoTracking().SingleOrDefaultAsync(c => c.GroupId == groupId));

    protected Task<List<FailedMessageGroupEntity>> GetGroups(Guid uniqueMessageId) =>
        Query(dbContext => dbContext.FailedMessageGroups
            .AsNoTracking()
            .Where(g => g.FailedMessageUniqueId == uniqueMessageId)
            .ToListAsync());

    protected Task<List<KnownEndpointEntity>> GetKnownEndpoints(IReadOnlyCollection<Guid> ids) =>
        Query(dbContext => dbContext.KnownEndpoints.AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync());

    protected async Task Store<T>(params T[] entities) where T : class
    {
        using var scope = ServiceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ServiceControlDbContext>();

        dbContext.Set<T>().AddRange(entities);

        await dbContext.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
    }

    protected Task<int> CountRetryRows(Guid uniqueMessageId) =>
        Query(dbContext => dbContext.FailedMessageRetries.AsNoTracking().CountAsync(r => r.UniqueMessageId == uniqueMessageId));

    protected async Task SetCheckpoint(string categoryId, MigrationCategoryState state)
    {
        var store = ServiceProvider.GetRequiredService<IMigrationCheckpointStore>();
        var existing = await store.Read(categoryId);
        await store.Upsert(existing is null
            ? new MigrationCheckpoint(categoryId, state, null, 0, 0, null, null, null, null, null, null)
            : existing with { State = state });
    }

    protected Task RunRetentionSweep() =>
        ServiceProvider.GetServices<IHostedService>().OfType<RetentionSweeper>().Single().SweepNow(TestContext.CurrentContext.CancellationToken);

    protected async Task<T> Query<T>(Func<ServiceControlDbContext, Task<T>> query)
    {
        using var scope = ServiceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ServiceControlDbContext>();

        return await query(dbContext);
    }

    protected async Task InDialectTransaction(Func<IFailedMessageIngestionSqlDialect, ServiceControlDbContext, CancellationToken, Task> work)
    {
        using var scope = ServiceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ServiceControlDbContext>();
        var dialect = scope.ServiceProvider.GetRequiredService<IFailedMessageIngestionSqlDialect>();

        var strategy = dbContext.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync();

            await work(dialect, dbContext, TestContext.CurrentContext.CancellationToken);

            await transaction.CommitAsync();
        });
    }
}
