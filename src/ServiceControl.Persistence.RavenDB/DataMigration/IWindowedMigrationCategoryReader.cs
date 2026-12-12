#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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

    IAsyncEnumerable<MigrationBatch> ReadNewestFirst(MigrationDateCursor? resumeAfter, DateTime? copiesFrom, int batchSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks, before the migration starts, that <see cref="ReadNewestFirst" /> will be able to walk this category's index.
    /// Returns a note when the index is still catching up, or null, and throws when the operator must fix the index first.
    /// </summary>
    Task<string?> CheckIndexBeforeTheMigration(CancellationToken cancellationToken = default);
}
