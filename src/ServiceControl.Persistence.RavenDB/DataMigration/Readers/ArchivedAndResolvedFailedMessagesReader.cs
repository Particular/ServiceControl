#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration.Readers;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Raven.Client;
using Raven.Client.Documents.Session;
using ServiceControl.MessageFailures;
using ServiceControl.MessageFailures.Api;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Reads the archived and resolved failed messages newest first by when RavenDB last modified them, through
/// <see cref="FailedMessageViewIndex" />. For one of these messages the last change is normally when it was archived or
/// resolved. Each row says when retention removes it.
/// </summary>
sealed class ArchivedAndResolvedFailedMessagesReader(RavenReadOnlySourceLifecycle lifecycle) : WindowedMigrationCategoryReader<FailedMessage>(lifecycle)
{
    public override string CategoryId => MigrationCategoryIds.ArchivedAndResolvedFailedMessages;

    public override async IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var stream = new FailedMessageStream(Lifecycle);
        var project = stream.Project(MigrationCategoryRegistry.ArchivedAndResolvedStatuses, copiesFrom: copiesFrom, statesExpiry: true);

        // The index must hold every message with a copied status, as the unresolved and recent readers require, because a
        // message it left out would be missed for good: a date walk has no full read to fall back on.
        await foreach (var batch in NewestFirst<FailedMessageViewIndex.SortAndFilterOptions, FailedMessageViewIndex>(
            FailedMessageIdGenerator.CollectionName,
            Field,
            query => query.WhereIn(nameof(FailedMessage.Status), StatusValues(MigrationCategoryRegistry.ArchivedAndResolvedStatuses)),
            EveryCopiedDocument,
            resumeAfter,
            copiesFrom,
            batchSize,
            project,
            cancellationToken))
        {
            yield return batch;
        }
    }

    public override Task<string?> CheckIndexBeforeTheMigration(CancellationToken cancellationToken = default) =>
        CheckIndex<FailedMessageViewIndex.SortAndFilterOptions, FailedMessageViewIndex>(FailedMessageIdGenerator.CollectionName, EveryCopiedDocument, cancellationToken);

    static IAsyncDocumentQuery<FailedMessageViewIndex.SortAndFilterOptions> EveryCopiedDocument(IAsyncDocumentQuery<FailedMessageViewIndex.SortAndFilterOptions> query) =>
        query.WhereIn(nameof(FailedMessage.Status), StatusValues(FailedMessageStream.CopiedStatuses));

    static object[] StatusValues(IEnumerable<FailedMessageStatus> statuses) => [.. statuses.Select(status => (object)(int)status)];

    // The index maps RavenDB's @last-modified to its ticks, so the walk date is read from the same metadata.
    static readonly NewestFirstField<FailedMessage> Field = NewestFirstField<FailedMessage>.Ticks(
        nameof(FailedMessageViewIndex.SortAndFilterOptions.LastModified),
        result => (FailedMessageStream.ReadMetadataDate(result, Constants.Documents.Metadata.LastModified)
            ?? throw new InvalidOperationException($"The failed message document '{result.Id}' has no {Constants.Documents.Metadata.LastModified}, so the walk cannot tell where it is.")).Ticks);
}
