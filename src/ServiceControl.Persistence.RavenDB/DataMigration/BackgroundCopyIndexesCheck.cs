#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Refuses the migration while an index the background copy walks is broken, because the read-only source cannot deploy or
/// repair one. A stale index passes with a note, because RavenDB keeps indexing while ServiceControl is stopped.
/// </summary>
sealed class BackgroundCopyIndexesCheck(IReadOnlyCollection<IWindowedMigrationCategoryReader> readers) : IMigrationStartupCheck
{
    public string Name => "RavenDB indexes the background copy reads are usable";

    public string? CheckedAgainst { get; private set; }

    public async Task Run(CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();

        foreach (var reader in readers)
        {
            if (await reader.CheckIndexBeforeTheMigration(cancellationToken) is { } note)
            {
                notes.Add(note);
            }
        }

        CheckedAgainst = notes.Count > 0 ? string.Join("; ", notes) : null;
    }
}
