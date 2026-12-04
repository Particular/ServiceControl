#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration.Readers;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Raven.Client;
using Raven.Client.Documents.Commands;
using Raven.Client.Documents.Session;
using ServiceControl.Infrastructure;
using ServiceControl.MessageFailures;
using ServiceControl.MessageFailures.Api;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Reads the failed messages with one of a category's statuses. A reader can widen that to every message last modified at or after a cutoff,
/// or narrow it to those last modified inside a window. It queries <see cref="FailedMessageViewIndex" /> when the index can be trusted, and reads the whole collection otherwise.
/// </summary>
abstract class FailedMessageStatusReader(RavenReadOnlySourceLifecycle lifecycle, IReadOnlyCollection<FailedMessageStatus> statuses) : MigrationCategoryReader<FailedMessage>(lifecycle)
{
    /// <summary>
    /// Whether each row carries <see cref="MigrationMetadataKeys.ExpiresAt" />, which lets the engine skip a message retention would delete.
    /// A category that copies retry claims must not, because a skipped message loses its claim.
    /// </summary>
    protected virtual bool StatesExpiry => false;

    /// <summary>
    /// Streams the messages with the category's statuses in id order after <paramref name="resumeAfter" />, only those last modified at or after
    /// <paramref name="copiesFrom" /> when it is not null. Each resolved message says whether RavenDB holds an edit lock for it.
    /// </summary>
    protected async IAsyncEnumerable<MigrationBatch> ReadStatuses(string? resumeAfter, int batchSize, DateTime? copiesFrom, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var stream = new FailedMessageStream(Lifecycle);

        await foreach (var batch in ReadStatuses(await CanQueryIndex(cancellationToken), resumeAfter, batchSize, null, copiesFrom, cancellationToken))
        {
            yield return await stream.MarkEditLocks(batch, cancellationToken);
        }
    }

    /// <summary>
    /// Streams the messages with the category's statuses, or last modified at or after <paramref name="recentErrorsFrom" />, in id order after
    /// <paramref name="resumeAfter" />, and of those only the ones last modified at or after <paramref name="copiesFrom" />.
    /// It reads through the index or the whole collection as <paramref name="throughIndex" /> says, and a copy can switch between the two between runs.
    /// Throws <see cref="InvalidOperationException" /> when the source holds no document with the id in <paramref name="resumeAfter" />, unless the reader has a <c>MissingCursorLogger</c>.
    /// </summary>
    protected IAsyncEnumerable<MigrationBatch> ReadStatuses(bool throughIndex, string? resumeAfter, int batchSize, DateTime? recentErrorsFrom, DateTime? copiesFrom, CancellationToken cancellationToken = default)
    {
        var databaseName = Lifecycle.Settings.DatabaseName;
        var project = new FailedMessageStream(Lifecycle).Project(statuses, recentErrorsFrom, copiesFrom, StatesExpiry);

        return throughIndex
            ? ThroughIndex(databaseName, resumeAfter, batchSize, recentErrorsFrom, copiesFrom, project, cancellationToken)
            : Documents($"{FailedMessageIdGenerator.CollectionName}/", resumeAfter, batchSize, project, cancellationToken);
    }

    /// <summary>
    /// Waits for <see cref="FailedMessageViewIndex" /> to catch up, and says whether it can be queried. When the index is missing,
    /// errored or disabled, or does not hold every failed message with a status some category copies, it logs a warning and says no,
    /// and the whole collection is read instead.
    /// </summary>
    protected Task<bool> CanQueryIndex(CancellationToken cancellationToken = default) =>
        IndexHoldsEveryCopiedFailedMessage(Lifecycle.Settings.DatabaseName, cancellationToken);

    /// <summary>
    /// How many messages the read from <paramref name="copiesFrom" /> would yield. It counts through the index with the read's own filter
    /// when <see cref="CanQueryIndex" /> trusts the index, and walks the whole collection otherwise.
    /// </summary>
    protected async Task<long> CountStatuses(DateTime? copiesFrom, CancellationToken cancellationToken = default)
    {
        // Expiration can change the index after the trust check, so a stale count goes back to wait for it, as the trust check does.
        while (await CanQueryIndex(cancellationToken))
        {
            using var session = Lifecycle.OpenSession(Lifecycle.Settings.DatabaseName);
            var counted = await WhereSelected(Query(session).Statistics(out var statistics), null, copiesFrom).CountAsync(cancellationToken);

            if (!statistics.IsStale)
            {
                return counted;
            }
        }

        return await CountRows(ReadStatuses(false, null, CountBatchSize, null, copiesFrom, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// The RavenDB last-modified time of the unresolved message modified most recently, or null when there is none. ServiceControl is
    /// stopped during the copy, but RavenDB expiration can remove that message between calls. Through the index it is one query.
    /// Otherwise it walks every failed message once, holding only the newest time.
    /// </summary>
    protected async Task<DateTime?> LatestUnresolvedLastModified(bool throughIndex, CancellationToken cancellationToken = default)
    {
        using var session = Lifecycle.OpenSession(Lifecycle.Settings.DatabaseName);

        if (throughIndex)
        {
            var query = Query(session)
                .WhereEquals(nameof(FailedMessage.Status), (int)FailedMessageStatus.Unresolved)
                .OrderByDescending(nameof(FailedMessageViewIndex.SortAndFilterOptions.LastModified), OrderingType.Long)
                .Take(1);
            await using var newest = await session.Advanced.StreamAsync(query.OfType<FailedMessage>(), cancellationToken);

            return await newest.MoveNextAsync() ? FailedMessageStream.ReadMetadataDate(newest.Current, Constants.Documents.Metadata.LastModified) : null;
        }

        DateTime? latest = null;
        await using var all = await session.Advanced.StreamAsync<FailedMessage>($"{FailedMessageIdGenerator.CollectionName}/", token: cancellationToken);

        while (await all.MoveNextAsync())
        {
            if (all.Current.Document.Status == FailedMessageStatus.Unresolved
                && FailedMessageStream.ReadMetadataDate(all.Current, Constants.Documents.Metadata.LastModified) is { } modified
                && (latest is null || modified > latest))
            {
                latest = modified;
            }
        }

        return latest;
    }

    async IAsyncEnumerable<MigrationBatch> ThroughIndex(
        string databaseName,
        string? resumeAfter,
        int batchSize,
        DateTime? recentErrorsFrom,
        DateTime? copiesFrom,
        Func<StreamResult<FailedMessage>, MigrationRow?> project,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var session = Lifecycle.OpenSession(databaseName);

        await RavenDocumentStream.CheckCursor(session, CategoryId, databaseName, resumeAfter, MissingCursorLogger, cancellationToken);

        var query = WhereSelected(Query(session), recentErrorsFrom, copiesFrom);

        if (resumeAfter is not null)
        {
            query = query.AndAlso().WhereGreaterThan(DocumentId, resumeAfter);
        }

        await using var enumerator = await session.Advanced.StreamAsync(query.OrderBy(DocumentId).OfType<FailedMessage>(), cancellationToken);

        await foreach (var batch in RavenDocumentStream.Batches(enumerator, resumeAfter, batchSize, RavenDocumentStream.MaxDocumentsWalkedPerBatch, project))
        {
            yield return batch;
        }
    }

    // The same comparisons as FailedMessageStream.Project, on the ticks the index holds.
    IAsyncDocumentQuery<FailedMessageViewIndex.SortAndFilterOptions> WhereSelected(IAsyncDocumentQuery<FailedMessageViewIndex.SortAndFilterOptions> query, DateTime? recentErrorsFrom, DateTime? copiesFrom)
    {
        query = query.OpenSubclause().WhereIn(nameof(FailedMessage.Status), StatusValues(statuses));

        if (recentErrorsFrom is { } from)
        {
            query = query.OrElse().WhereGreaterThanOrEqual(nameof(FailedMessageViewIndex.SortAndFilterOptions.LastModified), from.Ticks);
        }

        query = query.CloseSubclause();

        if (copiesFrom is { } windowStart)
        {
            query = query.AndAlso().WhereGreaterThanOrEqual(nameof(FailedMessageViewIndex.SortAndFilterOptions.LastModified), windowStart.Ticks);
        }

        return query;
    }

    // A full read passes a document RavenDB could not index to the target to skip, and refuses a status no category copies,
    // but a query on the index sees neither, so either kind of document sends the copy back to a full read.
    Task<bool> IndexHoldsEveryCopiedFailedMessage(string databaseName, CancellationToken cancellationToken) =>
        RavenIndexTrust.HoldsEveryDocument(Lifecycle, databaseName, IndexName, FailedMessageIdGenerator.CollectionName, CategoryId, CountCopiedStatuses, logger, cancellationToken);

    static async Task<(long Indexed, QueryStatistics Statistics)> CountCopiedStatuses(IAsyncDocumentSession session, CancellationToken cancellationToken)
    {
        var indexed = await Query(session).Statistics(out var statistics).WhereIn(nameof(FailedMessage.Status), StatusValues(FailedMessageStream.CopiedStatuses)).CountAsync(cancellationToken);
        return (indexed, statistics);
    }

    static IAsyncDocumentQuery<FailedMessageViewIndex.SortAndFilterOptions> Query(IAsyncDocumentSession session) =>
        session.Advanced.AsyncDocumentQuery<FailedMessageViewIndex.SortAndFilterOptions, FailedMessageViewIndex>();

    static object[] StatusValues(IEnumerable<FailedMessageStatus> statuses) => statuses.Select(status => (object)(int)status).ToArray();

    static readonly string IndexName = new FailedMessageViewIndex().IndexName;
    static readonly ILogger<FailedMessageStatusReader> logger = LoggerUtil.CreateStaticLogger<FailedMessageStatusReader>();

    const string DocumentId = "id()";
}
