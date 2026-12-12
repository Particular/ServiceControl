#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Raven.Client.Documents.Commands;
using Raven.Client.Documents.Indexes;
using Raven.Client.Documents.Session;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// A windowed reader whose every row carries a <typeparamref name="TDocument" />, which is the type its category's writer
/// must take. Reading through <see cref="NewestFirst{TIndexEntry, TIndex}" /> ties the documents RavenDB streams to that type.
/// </summary>
abstract class WindowedMigrationCategoryReader<TDocument>(RavenReadOnlySourceLifecycle lifecycle) : IWindowedMigrationCategoryReader where TDocument : class
{
    /// <summary>
    /// The source connection, for a reader that opens sessions itself.
    /// </summary>
    protected RavenReadOnlySourceLifecycle Lifecycle { get; } = lifecycle;

    public abstract string CategoryId { get; }

    public Type DocumentType => typeof(TDocument);

    public abstract IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default);

    public abstract Task<string?> CheckIndexBeforeTheMigration(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the primary database's <typeparamref name="TIndex" /> through
    /// <see cref="RavenDocumentStream.CheckIndexBeforeTheMigration{TIndexEntry, TIndex}" />, with the same collection and
    /// <paramref name="everyCopiedDocument" /> that <see cref="NewestFirst{TIndexEntry, TIndex}" /> is given.
    /// </summary>
    protected Task<string?> CheckIndex<TIndexEntry, TIndex>(
        string collectionName,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> everyCopiedDocument,
        CancellationToken cancellationToken = default) where TIndex : AbstractIndexCreationTask, new() =>
        RavenDocumentStream.CheckIndexBeforeTheMigration<TIndexEntry, TIndex>(Lifecycle, CategoryId, Lifecycle.Settings.DatabaseName, collectionName, everyCopiedDocument, cancellationToken);

    /// <summary>
    /// Walks the primary database's <typeparamref name="TIndex" /> newest first through
    /// <see cref="RavenDocumentStream.NewestFirst{TIndexEntry, TIndex, TDocument}" />, with this category's id and the walk
    /// limit every reader shares, <see cref="RavenDocumentStream.MaxDocumentsWalkedPerBatch" />.
    /// </summary>
    protected IAsyncEnumerable<MigrationBatch> NewestFirst<TIndexEntry, TIndex>(
        string collectionName,
        NewestFirstField<TDocument> field,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> filter,
        Func<IAsyncDocumentQuery<TIndexEntry>, IAsyncDocumentQuery<TIndexEntry>> everyCopiedDocument,
        MigrationDateCursor? resumeAfter,
        DateTime? copiesFrom,
        int batchSize,
        Func<StreamResult<TDocument>, MigrationRow?> project,
        CancellationToken cancellationToken = default) where TIndex : AbstractIndexCreationTask, new() =>
        RavenDocumentStream.NewestFirst<TIndexEntry, TIndex, TDocument>(
            Lifecycle,
            CategoryId,
            Lifecycle.Settings.DatabaseName,
            collectionName,
            field,
            filter,
            everyCopiedDocument,
            resumeAfter,
            copiesFrom,
            batchSize,
            RavenDocumentStream.MaxDocumentsWalkedPerBatch,
            project,
            cancellationToken);
}
