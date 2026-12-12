#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Raven.Client.Documents.Commands;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Documents.Queries;
using Raven.Client.Documents.Session;
using ServiceControl.Infrastructure;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Reads RavenDB documents for a migration category and hands them back in batches: in id order, most often every
/// document whose id starts with a prefix, or newest first through an index for a background category. Id order lets a
/// copy resume because a resume asks RavenDB to start after the last id it copied rather than to skip a count; a
/// newest-first walk resumes after the walk date and id of the last document it passed.
/// </summary>
static class RavenDocumentStream
{
    /// <summary>
    /// The most documents one batch reads before it is handed back, even if it holds few rows or none. Every batch is
    /// one commit, so a long run of documents that make no row costs one commit per this many documents rather than one
    /// per batch size, while the cursor is still saved every few seconds and a resume reads at most this many documents again.
    /// </summary>
    public const int MaxDocumentsWalkedPerBatch = 10_000;

    /// <summary>
    /// Streams the documents whose id starts with <paramref name="prefix" />, after <paramref name="resumeAfter" />, and yields a batch as soon as it holds <paramref name="batchSize" /> rows, or once it has read <paramref name="maxDocumentsWalkedPerBatch" /> documents, even if it holds few rows or none. A batch never holds more than <paramref name="batchSize" /> rows, but when <paramref name="project" /> returns null for some documents, one batch can cover more documents than that. If any documents were read after the last such batch, it yields one more batch for them, even an empty one, so the cursor past them is saved. When <paramref name="project" /> never returns null and <paramref name="batchSize" /> is no more than <paramref name="maxDocumentsWalkedPerBatch" />, every batch but the last holds exactly <paramref name="batchSize" /> rows. Throws <see cref="InvalidOperationException" /> when the source holds no document with the id in <paramref name="resumeAfter" />, unless <paramref name="missingCursorLogger" /> is given, when it logs a warning there and reads on from the next id.
    /// </summary>
    public static async IAsyncEnumerable<MigrationBatch> ByPrefix<TDocument>(
        RavenReadOnlySourceLifecycle lifecycle,
        string categoryId,
        string databaseName,
        string prefix,
        string? resumeAfter,
        int batchSize,
        int maxDocumentsWalkedPerBatch,
        Func<StreamResult<TDocument>, MigrationRow?> project,
        ILogger? missingCursorLogger = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where TDocument : class
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDocumentsWalkedPerBatch);

        using var session = lifecycle.OpenSession(databaseName);

        await CheckCursor(session, categoryId, databaseName, resumeAfter, missingCursorLogger, cancellationToken);

        await using var enumerator = await session.Advanced.StreamAsync<TDocument>(
            prefix, startAfter: resumeAfter, token: cancellationToken);

        await foreach (var batch in Batches(enumerator, resumeAfter, batchSize, maxDocumentsWalkedPerBatch, project))
        {
            yield return batch;
        }
    }

    /// <summary>
    /// Handles a cursor whose document the source no longer holds: refuses through <see cref="RefuseMissingCursor" /> when
    /// <paramref name="missingCursorLogger" /> is null, and otherwise logs a warning and lets the read carry on from the next id.
    /// </summary>
    public static async Task CheckCursor(IAsyncDocumentSession session, string categoryId, string databaseName, string? resumeAfter, ILogger? missingCursorLogger, CancellationToken cancellationToken = default)
    {
        // RavenDB starts a stream after whatever id it is given, even one that does not exist, so a stale cursor would skip rows nothing has copied.
        if (missingCursorLogger is null)
        {
            await RefuseMissingCursor(session, categoryId, databaseName, resumeAfter, cancellationToken);
        }
        else if (resumeAfter is not null && !await session.Advanced.ExistsAsync(resumeAfter, cancellationToken))
        {
            missingCursorLogger.LogWarning("Copying {CategoryId} resumes after {Cursor}, which the RavenDB database {DatabaseName} no longer holds. RavenDB most likely deleted it when it expired, and the copy carries on from the next item. If RavenDB was restored from a backup or replaced since the copy started, items may have been skipped or may be copied twice", categoryId, resumeAfter, databaseName);
        }
    }

    /// <summary>
    /// Checks that the cursor names a document the source still holds. The cursor comes from the target's checkpoint, so
    /// if the source has no document with that id, either the copy is now reading a different database or the document was
    /// deleted since, and resuming after it could skip rows that were never copied. Throws
    /// <see cref="InvalidOperationException" /> when <paramref name="resumeAfter" /> is not null and the source holds no document with that id.
    /// </summary>
    public static async Task RefuseMissingCursor(IAsyncDocumentSession session, string categoryId, string databaseName, string? resumeAfter, CancellationToken cancellationToken = default)
    {
        if (resumeAfter is not null && !await session.Advanced.ExistsAsync(resumeAfter, cancellationToken))
        {
            // Only a required category can be retried from the command line; ServicePulse retries an optional one.
            var retry = MigrationCategoryRegistry.KindOf(categoryId) == MigrationCategoryKind.Required
                ? $"Run --start-data-migration --retry={categoryId}"
                : "Retry the category in ServicePulse";

            throw new InvalidOperationException(
                $"The migration cannot resume the '{categoryId}' category after '{resumeAfter}', because the RavenDB database '{databaseName}' no longer holds a document with that id. The likeliest cause is that the document expired and RavenDB deleted it while the copy was interrupted, which can happen to any archived or resolved message. {retry} to copy the category again from the start. If RavenDB was instead restored from a backup or the migration now reads a different database, point it back at the database this copy started from and restart.");
        }
    }

    /// <summary>
    /// Walks <typeparamref name="TIndex" /> newest first, ordered by <paramref name="field" /> and then by RavenDB's own
    /// <c>id()</c>, both descending, and yields batches by the rules <see cref="ByPrefix{TDocument}" /> describes. It reads the
    /// documents <paramref name="filter" /> selects, after <paramref name="resumeAfter" /> in walk order, or from the newest when
    /// it is null, down to <paramref name="copiesFrom" />, inclusive, or to the oldest when it is null. Each batch's cursor is the
    /// <see cref="MigrationDateCursor" /> of the last document it read. The cursor document need not exist any more, because
    /// the cursor names a position, not a document. Before it queries, it refuses an index that is missing or deployed with
    /// other maps, waits until the index is caught up, refuses one that is errored or disabled, and refuses one that holds
    /// fewer of the documents <paramref name="everyCopiedDocument" /> selects than <paramref name="collectionName" /> holds,
    /// because a walk through such an index would leave documents out. Every refusal is an <see cref="InvalidOperationException" />.
    /// </summary>
    public static async IAsyncEnumerable<MigrationBatch> NewestFirst<TIndexEntry, TIndex, TDocument>(
        RavenReadOnlySourceLifecycle lifecycle,
        string categoryId,
        string databaseName,
        string collectionName,
        NewestFirstField<TDocument> field,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> filter,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> everyCopiedDocument,
        MigrationDateCursor? resumeAfter,
        DateTime? copiesFrom,
        int batchSize,
        int maxDocumentsWalkedPerBatch,
        Func<StreamResult<TDocument>, MigrationRow?> project,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where TIndex : AbstractIndexCreationTask, new() where TDocument : class
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDocumentsWalkedPerBatch);

        var index = new TIndex();

        await RefuseUndeployedIndex(lifecycle, databaseName, index, categoryId, cancellationToken);
        await RefuseIncompleteIndex<TIndexEntry, TIndex>(lifecycle, categoryId, databaseName, collectionName, index.IndexName, everyCopiedDocument, cancellationToken);

        using var session = lifecycle.OpenSession(databaseName);

        var query = WalkQuery(filter(session.Advanced.AsyncDocumentQuery<TIndexEntry, TIndex>()), field, resumeAfter, copiesFrom);

        await using var enumerator = await session.Advanced.StreamAsync(query.OfType<TDocument>(), cancellationToken);

        await foreach (var batch in Batches(enumerator, resumeAfter?.ToString(), batchSize, maxDocumentsWalkedPerBatch, project, result => new MigrationDateCursor(field.WalkDateOf(result), result.Id).ToString()))
        {
            yield return batch;
        }
    }

    /// <summary>
    /// The query a newest-first walk streams: the rows at or after <paramref name="copiesFrom" /> that come after
    /// <paramref name="resumeAfter" /> in walk order, newest first, with <c>id()</c> breaking ties on one instant.
    /// </summary>
    static IAsyncDocumentQuery<TIndexEntry> WalkQuery<TIndexEntry, TDocument>(
        IAsyncDocumentQuery<TIndexEntry> query,
        NewestFirstField<TDocument> field,
        MigrationDateCursor? resumeAfter,
        DateTime? copiesFrom)
    {
        if (copiesFrom is { } bound)
        {
            query = field.IsTicks ? query.WhereGreaterThanOrEqual(field.Name, bound.Ticks) : query.WhereGreaterThanOrEqual(field.Name, bound);
        }

        if (resumeAfter is { } cursor)
        {
            query = query.OpenSubclause();
            query = field.IsTicks ? query.WhereLessThan(field.Name, cursor.At.Ticks) : query.WhereLessThan(field.Name, cursor.At);
            query = query.OrElse().OpenSubclause();
            // Equality on a DateTime field compares RavenDB's stored text, so one instant is matched as a range instead.
            query = field.IsTicks ? query.WhereEquals(field.Name, cursor.At.Ticks) : query.WhereBetween(field.Name, cursor.At, cursor.At);
            query = query.WhereLessThan(DocumentId, cursor.SourceId).CloseSubclause().CloseSubclause();
        }

        query = field.IsTicks ? query.OrderByDescending(field.Name, OrderingType.Long) : query.OrderByDescending(field.Name);

        return query.AddOrder(DocumentId, descending: true, OrderingType.String);
    }

    /// <summary>
    /// Checks, before the migration starts, that the background copy of <paramref name="categoryId" /> will be able to walk
    /// <typeparamref name="TIndex" /> newest first. Returns a note when the index is still catching up, which only delays that
    /// copy, or null. Throws <see cref="InvalidOperationException" /> naming the remedy when the index is missing, from another
    /// version, errored, disabled or holds fewer documents than the collection.
    /// </summary>
    public static async Task<string?> CheckIndexBeforeTheMigration<TIndexEntry, TIndex>(
        RavenReadOnlySourceLifecycle lifecycle,
        string categoryId,
        string databaseName,
        string collectionName,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> everyCopiedDocument,
        CancellationToken cancellationToken = default) where TIndex : AbstractIndexCreationTask, new()
    {
        var index = new TIndex();

        if (!await IsDeployedAsDefined(lifecycle, databaseName, index, cancellationToken))
        {
            throw new InvalidOperationException(
                $"The RavenDB index {index.IndexName} in {databaseName} is missing or was deployed by another version of ServiceControl, so the background copy cannot read {categoryId}. Start ServiceControl on RavenDB so it deploys the index, wait until RavenDB has finished indexing, stop ServiceControl, and run --start-data-migration again.");
        }

        var statistics = await lifecycle.DocumentStore.Maintenance.ForDatabase(databaseName).SendAsync(new GetStatisticsOperation(), cancellationToken);
        var deployed = statistics.Indexes.Single(candidate => candidate.Name == index.IndexName);

        if (deployed.State is IndexState.Error or IndexState.Disabled)
        {
            throw new InvalidOperationException(
                $"The RavenDB index {index.IndexName} in {databaseName} is {deployed.State}, so the background copy cannot read {categoryId}. RavenDB Studio shows why. Fix or enable the index there, wait until RavenDB has finished indexing, and run --start-data-migration again.");
        }

        if (deployed.IsStale || await CountIndexed<TIndexEntry, TIndex>(lifecycle, databaseName, collectionName, everyCopiedDocument, cancellationToken) is not { } count)
        {
            return $"{index.IndexName} is still indexing, and the background copy of {categoryId} waits for it";
        }

        if (count.Indexed != count.Stored)
        {
            throw new InvalidOperationException(
                $"The RavenDB index {index.IndexName} in {databaseName} holds {count.Indexed} of the {count.Stored} documents in {collectionName} that a category copies, so the background copy would leave documents out of {categoryId}. RavenDB Studio lists the documents it could not index. Fix them in RavenDB, wait until RavenDB has finished indexing, and run --start-data-migration again.");
        }

        return null;
    }

    /// <summary>
    /// Refuses an index this source cannot walk because <see cref="IsDeployedAsDefined" /> says no. The read-only source
    /// cannot deploy it. Throws <see cref="InvalidOperationException" /> naming the index, the database, the category and the remedy.
    /// </summary>
    static async Task RefuseUndeployedIndex(RavenReadOnlySourceLifecycle lifecycle, string databaseName, AbstractIndexCreationTask index, string categoryId, CancellationToken cancellationToken)
    {
        if (!await IsDeployedAsDefined(lifecycle, databaseName, index, cancellationToken))
        {
            throw new InvalidOperationException(
                $"The RavenDB index {index.IndexName} in {databaseName} is missing or was deployed by another version of ServiceControl, so {categoryId} cannot be copied newest first. ServiceControl cannot run on RavenDB again once it has opened on SQL, so abandon {categoryId}.");
        }
    }

    /// <summary>
    /// False when the index is missing, or was deployed with other maps than this build defines, which a database last run
    /// by another version of ServiceControl holds. Only the maps are compared, because ServiceControl deploys each index with
    /// its own search engine configuration.
    /// </summary>
    static async Task<bool> IsDeployedAsDefined(RavenReadOnlySourceLifecycle lifecycle, string databaseName, AbstractIndexCreationTask index, CancellationToken cancellationToken)
    {
        var deployed = await lifecycle.DocumentStore.Maintenance.ForDatabase(databaseName).SendAsync(new GetIndexOperation(index.IndexName), cancellationToken);

        index.Conventions ??= lifecycle.DocumentStore.Conventions;

        return deployed is not null && !deployed.Compare(index.CreateIndexDefinition()).HasFlag(IndexDefinitionCompareDifferences.Maps);
    }

    // A streaming query does not wait for indexing, and an index that left a document out would hide it from the walk
    // for good, because a date walk has no full-read fallback: a collection streams in id order, not date order.
    static async Task RefuseIncompleteIndex<TIndexEntry, TIndex>(
        RavenReadOnlySourceLifecycle lifecycle,
        string categoryId,
        string databaseName,
        string collectionName,
        string indexName,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> everyCopiedDocument,
        CancellationToken cancellationToken) where TIndex : AbstractIndexCreationTask, new()
    {
        for (var attempt = 0; attempt < MaxCountAttempts; attempt++)
        {
            await WaitUntilCaughtUp(lifecycle, categoryId, databaseName, indexName, CatchUpLimit, cancellationToken);

            if (await CountIndexed<TIndexEntry, TIndex>(lifecycle, databaseName, collectionName, everyCopiedDocument, cancellationToken) is not { } count)
            {
                continue;
            }

            if (count.Indexed == count.Stored)
            {
                return;
            }

            throw new InvalidOperationException(
                $"The RavenDB index {indexName} in {databaseName} holds {count.Indexed} of the {count.Stored} documents in {collectionName} that a category copies, so walking it would leave documents out of {categoryId}. RavenDB Studio lists the documents it could not index. Fix them in RavenDB, or abandon {categoryId}.");
        }

        throw new InvalidOperationException(
            $"The documents in {collectionName} kept changing while the RavenDB index {indexName} in {databaseName} was counted, so {categoryId} cannot check that the index holds them all. The next run tries again.");
    }

    /// <summary>
    /// Counts the copied documents the index holds and the documents the collection holds. Returns null when the index is
    /// stale or the collection changed during the count, because the two numbers cannot be compared then.
    /// </summary>
    static async Task<(long Indexed, long Stored)?> CountIndexed<TIndexEntry, TIndex>(
        RavenReadOnlySourceLifecycle lifecycle,
        string databaseName,
        string collectionName,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> everyCopiedDocument,
        CancellationToken cancellationToken) where TIndex : AbstractIndexCreationTask, new()
    {
        // Expiration keeps deleting documents during the copy, so the collection is counted before and after the index.
        var storedBefore = await StoredDocuments(lifecycle, databaseName, collectionName, cancellationToken);
        int indexed;
        QueryStatistics statistics;

        using (var session = lifecycle.OpenSession(databaseName))
        {
            indexed = await everyCopiedDocument(session.Advanced.AsyncDocumentQuery<TIndexEntry, TIndex>()).Statistics(out statistics).CountAsync(cancellationToken);
        }

        var storedAfter = await StoredDocuments(lifecycle, databaseName, collectionName, cancellationToken);

        return statistics.IsStale || storedBefore != storedAfter ? null : (indexed, storedBefore);
    }

    /// <summary>
    /// Waits until the index is no longer stale, polling RavenDB's statistics. Throws <see cref="InvalidOperationException" />
    /// when the index is missing, errored or disabled, or when it is still stale after <paramref name="limit" />.
    /// </summary>
    public static async Task WaitUntilCaughtUp(RavenReadOnlySourceLifecycle lifecycle, string categoryId, string databaseName, string indexName, TimeSpan limit, CancellationToken cancellationToken = default)
    {
        var waiting = Stopwatch.StartNew();
        var nextLog = TimeSpan.Zero;

        while (true)
        {
            var statistics = await lifecycle.DocumentStore.Maintenance.ForDatabase(databaseName).SendAsync(new GetStatisticsOperation(), cancellationToken);
            var index = statistics.Indexes.SingleOrDefault(candidate => candidate.Name == indexName);

            if (index is null)
            {
                throw new InvalidOperationException($"The RavenDB index {indexName} in {databaseName} is missing, so {categoryId} cannot be copied newest first. ServiceControl cannot run on RavenDB again once it has opened on SQL, so abandon {categoryId}.");
            }

            if (index.State is IndexState.Error or IndexState.Disabled)
            {
                throw new InvalidOperationException($"The RavenDB index {indexName} in {databaseName} is {index.State}, so {categoryId} cannot be copied newest first. RavenDB Studio shows why. Fix or enable the index there, then resume the copy.");
            }

            if (!index.IsStale)
            {
                return;
            }

            if (waiting.Elapsed >= limit)
            {
                throw new InvalidOperationException($"The RavenDB index {indexName} in {databaseName} is still catching up after {waiting.Elapsed:hh\\:mm\\:ss}, so {categoryId} cannot be copied newest first yet. RavenDB Studio shows the indexing progress. Resume the copy to wait again.");
            }

            if (waiting.Elapsed >= nextLog)
            {
                logger.LogInformation("Waiting for the RavenDB index {IndexName} in {DatabaseName} to catch up before copying {CategoryId} newest first, waited {Waited} so far", indexName, databaseName, categoryId, waiting.Elapsed);
                nextLog += LogEvery;
            }

            await Task.Delay(PollEvery, cancellationToken);
        }
    }

    static async Task<long> StoredDocuments(RavenReadOnlySourceLifecycle lifecycle, string databaseName, string collectionName, CancellationToken cancellationToken) =>
        (await lifecycle.DocumentStore.Maintenance.ForDatabase(databaseName).SendAsync(new GetCollectionStatisticsOperation(), cancellationToken))
        .Collections.GetValueOrDefault(collectionName);

    /// <summary>
    /// Groups the documents from a RavenDB stream into batches, by the rules <see cref="ByPrefix{TDocument}" /> describes:
    /// a batch goes out once it holds <paramref name="batchSize" /> rows or has read <paramref name="maxDocumentsWalkedPerBatch" />
    /// documents, and one last batch goes out for any documents read after that, even if it holds no rows. The stream must return
    /// documents in id order, or a resume would start in the wrong place. <paramref name="resumeAfter" /> is the id the stream
    /// started after, or null. <paramref name="project" /> turns a document into a row, or returns null for a document the category
    /// does not copy, and the cursor still moves past that document. Each batch's cursor is the id of the last document it read.
    /// An empty stream yields nothing.
    /// </summary>
    public static IAsyncEnumerable<MigrationBatch> Batches<TDocument>(
        IAsyncEnumerator<StreamResult<TDocument>> enumerator,
        string? resumeAfter,
        int batchSize,
        int maxDocumentsWalkedPerBatch,
        Func<StreamResult<TDocument>, MigrationRow?> project) =>
        Batches(enumerator, resumeAfter, batchSize, maxDocumentsWalkedPerBatch, project, result => result.Id);

    /// <summary>
    /// Groups the documents from a RavenDB stream into batches as <see cref="Batches{TDocument}(IAsyncEnumerator{StreamResult{TDocument}}, string?, int, int, Func{StreamResult{TDocument}, MigrationRow?})" />
    /// does, with each batch's cursor taken from the last document it read by <paramref name="cursorOf" />. The stream must
    /// return documents in the order the cursor resumes from.
    /// </summary>
    public static async IAsyncEnumerable<MigrationBatch> Batches<TDocument>(
        IAsyncEnumerator<StreamResult<TDocument>> enumerator,
        string? resumeAfter,
        int batchSize,
        int maxDocumentsWalkedPerBatch,
        Func<StreamResult<TDocument>, MigrationRow?> project,
        Func<StreamResult<TDocument>, string> cursorOf)
    {
        var rows = new List<MigrationRow>(batchSize);
        var cursor = resumeAfter;
        var lastYielded = resumeAfter;
        var walkedSinceYield = 0;

        while (await enumerator.MoveNextAsync())
        {
            // The cursor moves on every document the stream hands back, even one that becomes no row, so a resume never walks it again.
            cursor = cursorOf(enumerator.Current);
            walkedSinceYield++;

            if (project(enumerator.Current) is { } row)
            {
                rows.Add(row);
            }

            // Handing back a batch at the document cap saves progress through a long run of documents that make no row.
            if (rows.Count == batchSize || walkedSinceYield == maxDocumentsWalkedPerBatch)
            {
                yield return new MigrationBatch(rows, cursor);
                rows = new List<MigrationRow>(batchSize);
                lastYielded = cursor;
                walkedSinceYield = 0;
            }
        }

        // A tail whose documents all became no row still goes out, empty, so that the cursor past them is saved.
        if (rows.Count > 0 || cursor != lastYielded)
        {
            yield return new MigrationBatch(rows, cursor!);
        }
    }

    public static MigrationRow WholeDocument<TDocument>(StreamResult<TDocument> result) where TDocument : class =>
        new(result.Id, result.Document, NoMetadata);

    static readonly IReadOnlyDictionary<string, object?> NoMetadata = ReadOnlyDictionary<string, object?>.Empty;
    static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LogEvery = TimeSpan.FromSeconds(30);
    static readonly TimeSpan CatchUpLimit = TimeSpan.FromMinutes(30);
    static readonly ILogger logger = LoggerUtil.CreateStaticLogger(typeof(RavenDocumentStream));

    const int MaxCountAttempts = 5;
    const string DocumentId = "id()";
}
