#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Refuses a source whose database lacks an index the background copy walks, or holds one deployed with other maps,
/// which a database last run by an older version does. The read-only source cannot deploy it, so the operator has to
/// hear it before ServiceControl opens on SQL. Whether each index is caught up and complete is checked by every walk.
/// </summary>
sealed class WindowedIndexesAreDeployedCheck(RavenReadOnlySourceLifecycle lifecycle, IReadOnlyCollection<IWindowedMigrationCategoryReader> readers) : IMigrationStartupCheck
{
    public string Name => "the indexes the background copy walks are deployed";

    public async Task Run(CancellationToken cancellationToken = default)
    {
        foreach (var reader in readers)
        {
            await RavenDocumentStream.RefuseUndeployedIndex(lifecycle, lifecycle.Settings.DatabaseName, reader.Index, categoryId: null, cancellationToken);
        }
    }
}
