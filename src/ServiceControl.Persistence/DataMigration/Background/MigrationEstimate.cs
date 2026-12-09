#nullable enable
namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>
/// The estimate of how many rows a category copies, which the engine stores when it reaches the category and which a start
/// and a copies-from change store when they save the row.
/// </summary>
public static class MigrationEstimate
{
    /// <summary>
    /// Asks the opened <paramref name="source" /> for the estimate. The estimate only feeds a progress percentage, so a source that cannot give one must never stop the copy or the action: it logs a warning and answers null.
    /// </summary>
    public static async Task<long?> Of(IMigrationSource source, MigrationCategory category, DateTime? copiesFrom, ILogger logger, CancellationToken cancellationToken = default)
    {
        try
        {
            return await source.EstimateCount(category, copiesFrom, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not estimate how many rows category {CategoryId} copies, so its progress shows no total until a later run estimates it", category.Id);
            return null;
        }
    }
}
