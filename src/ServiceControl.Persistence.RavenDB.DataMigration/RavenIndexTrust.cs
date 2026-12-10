#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;

/// <summary>
/// Says whether a migration reader can trust a RavenDB index to see every document it would otherwise walk. It waits for the index to
/// catch up, and says no, with a warning, when the index is missing, errored or disabled or its count differs from the collection's.
/// </summary>
static class RavenIndexTrust
{
    public static async Task<bool> HoldsEveryDocument(
        RavenReadOnlySourceLifecycle lifecycle,
        string databaseName,
        string indexName,
        string collectionName,
        string categoryId,
        Func<IAsyncDocumentSession, CancellationToken, Task<(long Indexed, QueryStatistics Statistics)>> countIndexed,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        using var session = lifecycle.OpenSession(databaseName);

        while (true)
        {
            var index = await WaitForIndex(lifecycle, databaseName, indexName, categoryId, logger, cancellationToken);

            if (index is null || index.State is IndexState.Error or IndexState.Disabled)
            {
                logger.LogWarning("The RavenDB index {IndexName} in {DatabaseName} is {IndexState}, so copying {CategoryId} reads every document in {CollectionName} instead, which makes the copy slower", indexName, databaseName, index?.State.ToString() ?? "missing", categoryId, collectionName);
                return false;
            }

            // Expiration keeps deleting documents, so the collection is counted before and after the index count, because a deletion in between could hide a document the index left out.
            // A stale index count waits and counts again.
            var storedBefore = await StoredDocuments(lifecycle, databaseName, collectionName, cancellationToken);
            long indexed;
            QueryStatistics statistics;
            try
            {
                (indexed, statistics) = await countIndexed(session, cancellationToken);
            }
            catch (RavenException)
            {
                // RavenDB can mark the index errored after the wait saw it working, and then refuses the query. The next pass falls back to a full read.
                if ((await WaitForIndex(lifecycle, databaseName, indexName, categoryId, logger, cancellationToken))?.State is IndexState.Error or IndexState.Disabled)
                {
                    continue;
                }

                throw;
            }

            var storedAfter = await StoredDocuments(lifecycle, databaseName, collectionName, cancellationToken);

            if (statistics.IsStale)
            {
                continue;
            }

            if (indexed == storedBefore && indexed == storedAfter)
            {
                return true;
            }

            logger.LogWarning("The RavenDB collection {CollectionName} in {DatabaseName} held {StoredBefore} and then {StoredAfter} documents while its index {IndexName} held {Indexed} that copying {CategoryId} needs, so it reads every document in the collection instead, which makes the copy slower. The counts differ when RavenDB could not index a document, which the index errors in RavenDB Studio name, when a document is one the copy skips, or when expiration deleted documents during the count", collectionName, databaseName, storedBefore, storedAfter, indexName, indexed, categoryId);
            return false;
        }
    }

    static async Task<long> StoredDocuments(RavenReadOnlySourceLifecycle lifecycle, string databaseName, string collectionName, CancellationToken cancellationToken) =>
        (await lifecycle.DocumentStore.Maintenance.ForDatabase(databaseName).SendAsync(new GetCollectionStatisticsOperation(), cancellationToken))
        .Collections.GetValueOrDefault(collectionName);

    // A query on an index that is behind leaves out what it has not indexed yet, so a read through it misses documents
    // and a count through it comes up short. It waits rather than halts, because halting would need an operator to retry for a wait that is normally seconds.
    static async Task<IndexInformation?> WaitForIndex(RavenReadOnlySourceLifecycle lifecycle, string databaseName, string indexName, string categoryId, ILogger logger, CancellationToken cancellationToken)
    {
        var waiting = Stopwatch.StartNew();
        var nextLog = TimeSpan.Zero;

        while (true)
        {
            var statistics = await lifecycle.DocumentStore.Maintenance.ForDatabase(databaseName).SendAsync(new GetStatisticsOperation(), cancellationToken);
            var index = statistics.Indexes.SingleOrDefault(candidate => candidate.Name == indexName);

            // A missing, errored or disabled index never catches up, so waiting for it would keep ServiceControl closed for good.
            if (index is null || !index.IsStale || index.State is IndexState.Error or IndexState.Disabled)
            {
                return index;
            }

            if (waiting.Elapsed >= nextLog)
            {
                await LogWait(lifecycle, databaseName, indexName, categoryId, logger, waiting.Elapsed, cancellationToken);
                nextLog += LogEvery;
            }

            await Task.Delay(PollEvery, cancellationToken);
        }
    }

    // A paused index stays stale with its state still Normal, so without this the log reads exactly like an index that is merely slow.
    static async Task LogWait(RavenReadOnlySourceLifecycle lifecycle, string databaseName, string indexName, string categoryId, ILogger logger, TimeSpan waited, CancellationToken cancellationToken)
    {
        var indexing = await lifecycle.DocumentStore.Maintenance.ForDatabase(databaseName).SendAsync(new GetIndexingStatusOperation(), cancellationToken);
        var paused = indexing.Status == IndexRunningStatus.Paused
            || indexing.Indexes.Any(index => index.Name == indexName && index.Status == IndexRunningStatus.Paused);

        if (paused)
        {
            logger.LogWarning("Copying {CategoryId} is waiting for the RavenDB index {IndexName} in {DatabaseName}, but indexing is paused, so the copy waits until it is resumed in RavenDB Studio. Waited {Waited} so far", categoryId, indexName, databaseName, waited);
            return;
        }

        logger.LogInformation("Waiting for the RavenDB index {IndexName} in {DatabaseName} to catch up before copying {CategoryId}, waited {Waited} so far", indexName, databaseName, categoryId, waited);
    }

    static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LogEvery = TimeSpan.FromSeconds(30);
}
