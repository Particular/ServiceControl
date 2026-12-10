#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration.Readers;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.Session;
using ServiceControl.EventLog;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Reads the event log items out of the primary database, every one of them or only those raised inside the window.
/// It counts through <see cref="EventLogItems_ByRaisedAt" /> when that index holds every item, and walks the items otherwise.
/// </summary>
sealed class EventLogReader(RavenReadOnlySourceLifecycle lifecycle, ILogger<EventLogReader> logger) : MigrationCategoryReader<EventLogItem>(lifecycle), IWindowedMigrationCategoryReader
{
    public override string CategoryId => MigrationCategoryIds.EventLog;

    // RavenDB expires every item, and the category cannot start over once ServiceControl has opened, so a refusal would leave only Abandon.
    protected override ILogger MissingCursorLogger => logger;

    public override IAsyncEnumerable<MigrationBatch> Read(string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) =>
        WholeDocuments(Prefix, resumeAfter, batchSize, cancellationToken);

    public IAsyncEnumerable<MigrationBatch> Read(DateTime copiesFrom, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default) =>
        Documents(Prefix, resumeAfter, batchSize,
            result => result.Document.RaisedAt >= copiesFrom ? RavenDocumentStream.WholeDocument(result) : null, cancellationToken);

    public async Task<long> Count(DateTime copiesFrom, CancellationToken cancellationToken = default)
    {
        var databaseName = Lifecycle.Settings.DatabaseName;

        // Expiration can change the index after the trust check, so a stale count goes back to wait for it, as the trust check does.
        while (await RavenIndexTrust.HoldsEveryDocument(Lifecycle, databaseName, IndexName, CollectionName, CategoryId, CountIndexed, logger, cancellationToken))
        {
            using var session = Lifecycle.OpenSession(databaseName);

            // The same comparison as the windowed read, on the field the index maps.
            var counted = await Query(session).Statistics(out var statistics).WhereGreaterThanOrEqual(nameof(EventLogItem.RaisedAt), copiesFrom).CountAsync(cancellationToken);

            if (!statistics.IsStale)
            {
                return counted;
            }
        }

        return await CountRows(Read(copiesFrom, null, CountBatchSize, cancellationToken), cancellationToken);
    }

    static async Task<(long Indexed, QueryStatistics Statistics)> CountIndexed(IAsyncDocumentSession session, CancellationToken cancellationToken)
    {
        var indexed = await Query(session).Statistics(out var statistics).CountAsync(cancellationToken);
        return (indexed, statistics);
    }

    static IAsyncDocumentQuery<EventLogItem> Query(IAsyncDocumentSession session) =>
        session.Advanced.AsyncDocumentQuery<EventLogItem, EventLogItems_ByRaisedAt>();

    const string Prefix = EventLogItemIdGenerator.DocumentIdPrefix + "/";

    static readonly string IndexName = new EventLogItems_ByRaisedAt().IndexName;
    static readonly string CollectionName = DocumentConventions.DefaultGetCollectionName(typeof(EventLogItem));
}
