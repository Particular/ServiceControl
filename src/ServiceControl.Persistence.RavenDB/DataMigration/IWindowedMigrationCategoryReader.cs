#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Threading;
using Raven.Client.Documents.Indexes;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Which documents one background category is made of, and how they become rows, read newest first through an index.
/// ReadNewestFirst keeps the contract <see cref="IMigrationSource.ReadNewestFirst"/> sets out, for this one category. It
/// sits beside <see cref="IMigrationCategoryReader" /> rather than under it, because a windowed category has no id-ordered read.
/// </summary>
interface IWindowedMigrationCategoryReader
{
    /// <summary>The category this reader handles, named as in <see cref="MigrationCategoryIds" />.</summary>
    string CategoryId { get; }

    /// <summary>
    /// The type of <see cref="MigrationRow.Document" /> in every row <see cref="ReadNewestFirst" /> yields.
    /// </summary>
    Type DocumentType { get; }

    /// <summary>
    /// The index the walk reads, which <see cref="WindowedIndexesAreDeployedCheck" /> checks before the copy starts.
    /// </summary>
    AbstractIndexCreationTask Index { get; }

    IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default);
}
