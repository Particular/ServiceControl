#nullable enable
namespace ServiceControl.Migration;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Stores the source total on the row a start or a copies-from change is about to save, so a category the copier has not
/// reached yet already shows how many rows it has. It opens the source, which its caller disposes, on the first estimate, and only then. The status
/// API never creates one. An unavailable source or estimate leaves the total null, which the engine estimates when it
/// reaches the category.
/// </summary>
sealed class MigrationTotalEstimator(IMigrationSource source, ILogger logger)
{
    bool openAttempted;
    bool opened;

    public async Task<MigrationCheckpoint> WithTotal(MigrationCategory category, MigrationCheckpoint row, CancellationToken cancellationToken = default)
    {
        if (!await Open(cancellationToken))
        {
            return row;
        }

        return row with { SourceTotal = await MigrationEstimate.Of(source, category, row.CopiesFrom, logger, cancellationToken) };
    }

    async Task<bool> Open(CancellationToken cancellationToken)
    {
        if (openAttempted)
        {
            return opened;
        }

        openAttempted = true;

        try
        {
            await source.Open(cancellationToken);
            return opened = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not open the migration source to estimate how many rows a category copies, so its progress shows no total until the copier reaches it");
            return false;
        }
    }
}
