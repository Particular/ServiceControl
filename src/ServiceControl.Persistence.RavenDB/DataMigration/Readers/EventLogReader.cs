#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration.Readers;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Raven.Client.Documents.Conventions;
using ServiceControl.EventLog;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Reads the event log items newest first by when each was raised, through <see cref="EventLogItems_ByRaisedAt" />.
/// </summary>
sealed class EventLogReader(RavenReadOnlySourceLifecycle lifecycle) : WindowedMigrationCategoryReader<EventLogItem>(lifecycle)
{
    public override string CategoryId => MigrationCategoryIds.EventLog;

    public override IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default) =>
        NewestFirst<EventLogItem, EventLogItems_ByRaisedAt>(Collection, Field, query => query, query => query, resumeAfter, copiesFrom, batchSize, RavenDocumentStream.WholeDocument, cancellationToken);

    public override Task<string?> CheckIndexBeforeTheMigration(CancellationToken cancellationToken = default) =>
        CheckIndex<EventLogItem, EventLogItems_ByRaisedAt>(Collection, query => query, cancellationToken);

    public static readonly string Collection = DocumentConventions.DefaultGetCollectionName(typeof(EventLogItem));

    public static readonly NewestFirstField<EventLogItem> Field = NewestFirstField<EventLogItem>.Date(nameof(EventLogItem.RaisedAt), result => result.Document.RaisedAt);
}
