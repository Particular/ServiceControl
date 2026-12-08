namespace ServiceControl.Persistence.EFCore.DataMigration.Writers;

using Abstractions;
using DbContexts;
using Entities;
using Infrastructure;
using Microsoft.EntityFrameworkCore;
using ServiceControl.EventLog;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Writes the event log items under new keys from the database. An item the retention sweeper would delete is skipped as PastRetention.
/// An item with no category or event type, a value longer than its column or a character the database refuses is skipped as RequiredValueMissing, ValueTooLong or MalformedValue.
/// </summary>
sealed class EventLogWriter(IMigrationSqlDialect migrationDialect, EFPersisterSettings persisterSettings, TimeProvider timeProvider) : MigrationCategoryWriter<EventLogItem>, IStoreKeyedCategoryWriter
{
    public override string CategoryId => MigrationCategoryIds.EventLog;

    public override int BatchSize(ServiceControlDbContext dbContext) => StoreKeyedInsert.BatchSize;

    public override Task<long> Count(ServiceControlDbContext dbContext, CancellationToken cancellationToken = default) =>
        dbContext.EventLogItems.LongCountAsync(cancellationToken);

    // The event log copies after ServiceControl opens, so the table holds live rows a delete would take with it.
    public Task<int> DeleteCopiedRows(ServiceControlDbContext dbContext, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException($"Category {CategoryId} cannot be retried, because it copies after ServiceControl opens and its table holds live rows that a delete would remove.");

    protected override Task<PreparedBatch> PrepareDocuments(ServiceControlDbContext dbContext, IReadOnlyList<(MigrationRow Row, EventLogItem Document)> documents, CancellationToken cancellationToken = default)
    {
        // The sweeper's own cutoff and comparison, so the copy skips exactly the items a sweep would delete right now.
        var cutoff = timeProvider.GetUtcNow().UtcDateTime - persisterSettings.EventsRetentionPeriod;
        var textColumns = StoreKeyedInsert.TextColumns<EventLogItemEntity>(dbContext);
        List<EventLogItem> items = [];
        List<(string SourceId, MigrationSkipReason Reason, string Detail)> skips = [];

        foreach (var (row, item) in documents)
        {
            if (item.RaisedAt < cutoff)
            {
                skips.Add((row.SourceId, MigrationSkipReason.PastRetention, $"raised at {item.RaisedAt:O}, before the events retention cutoff of {cutoff:O}"));
            }
            else if (item.Category is null || item.EventType is null)
            {
                var column = item.Category is null ? nameof(EventLogItemEntity.Category) : nameof(EventLogItemEntity.EventType);
                skips.Add((row.SourceId, MigrationSkipReason.RequiredValueMissing, $"EventLogItems.{column} is NOT NULL and the document has no value for it"));
            }
            else if (StoreKeyedInsert.UnstorableValueSkip(textColumns, migrationDialect, row, EventLogItemRowMapper.Map(item)) is { } unstorable)
            {
                skips.Add(unstorable);
            }
            else
            {
                items.Add(item);
            }
        }

        return Task.FromResult(new PreparedBatch(
            (context, token) => StoreKeyedInsert.AddAll(context, items, EventLogItemRowMapper.Map, token),
            items.Count,
            skips,
            Merges: [])
        {
            RenumberedRows = items.Count == 0 ? null : "event log items"
        });
    }
}
