namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Implemented by a persister that can be read as the old database a migration copies from. Nothing here
/// writes to the source, because the old database has to stay usable if the migration is thrown away.
/// </summary>
public interface IMigrationSource : IAsyncDisposable
{
    /// <summary>
    /// Connects to the source read-only. Every other member except <see cref="SupportedCategoryIds" />,
    /// <see cref="Configuration" /> and <see cref="ContributedChecks" /> throws until this has run.
    /// </summary>
    Task Open(CancellationToken cancellationToken = default);

    /// <summary>
    /// The checks this source wants run before it is read for <paramref name="copying" />, in the order they must run. It answers before Open, so a failed earlier check can list them; run them only after Open.
    /// Required checks guard the offline command; optional checks guard the background copy after ServiceControl opens on the target.
    /// A check whose refusal advises going back to the old database must not contribute to the optional copy.
    /// </summary>
    IReadOnlyList<IMigrationStartupCheck> ContributedChecks(MigrationCategoryKind copying);

    /// <summary>
    /// The settings the source reads, each with where it came from. Answers before Open, so printing them opens nothing.
    /// </summary>
    IReadOnlyList<MigrationSettingValue> Configuration { get; }

    /// <summary>
    /// The version of the server the source reads. Call it after Open.
    /// </summary>
    Task<string> Version(CancellationToken cancellationToken = default);

    /// <summary>
    /// How many rows the source holds for one category, which the verify step of --start-data-migration reports.
    /// Counts only the rows dated at or after <paramref name="copiesFrom" />, as Read would yield them, or every row when it is null.
    /// </summary>
    Task<long> Count(MigrationCategory category, DateTime? copiesFrom, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a category in batches, after the checkpoint cursor, or from the start when it is null.
    /// Copies only the rows dated at or after <paramref name="copiesFrom" />, or every row when it is null.
    /// Throws when it no longer holds the cursor's row, unless the category's rows expire on their own,
    /// when it may warn and carry on from the next row.
    /// </summary>
    IAsyncEnumerable<MigrationBatch> Read(
        MigrationCategory category,
        DateTime? copiesFrom,
        string? resumeAfter,
        int batchSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one row's message body when Read did not attach it. The engine calls it only for a category that
    /// carries bodies, and only for a row whose body Read left null. Returns null when the source has no body for the row.
    /// </summary>
    Task<MigrationBody?> ReadBody(MigrationCategory category, string sourceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The categories this source can read. A category outside this set is never handed to the engine.
    /// Answers before Open and does not change across it.
    /// </summary>
    IReadOnlyCollection<string> SupportedCategoryIds { get; }

    /// <summary>
    /// The type of <see cref="MigrationRow.Document" /> in every row this source reads, for each category in
    /// <see cref="SupportedCategoryIds" />. The target's writer for the same category must take that type.
    /// Answers before Open and does not change across it.
    /// </summary>
    IReadOnlyDictionary<string, Type> DocumentTypes { get; }
}
