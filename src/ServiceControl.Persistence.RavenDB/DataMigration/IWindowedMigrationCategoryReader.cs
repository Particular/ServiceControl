#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// A reader whose category can copy only the rows dated inside a window, which the source's copiesFrom argument starts.
/// The plain <see cref="IMigrationCategoryReader.Read" /> still reads every row, for a category with no window.
/// </summary>
interface IWindowedMigrationCategoryReader : IMigrationCategoryReader
{
    /// <summary>
    /// Reads the category as the plain read does, but keeps only the rows dated at or after <paramref name="copiesFrom" />.
    /// A row outside the window still moves the cursor, so a batch can be empty.
    /// </summary>
    IAsyncEnumerable<MigrationBatch> Read(DateTime copiesFrom, string? resumeAfter, int batchSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// How many rows the windowed read would yield from <paramref name="copiesFrom" />.
    /// </summary>
    Task<long> Count(DateTime copiesFrom, CancellationToken cancellationToken = default);
}
