namespace ServiceControl.Migration;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// Copies the optional categories that have an unfinished, unpaused progress row, once when ServiceControl has started
/// and again after each wake, until every optional category is finished. A wake comes from <see cref="Wake" /> or from
/// the status API through the coordinator.
/// </summary>
sealed class OptionalCategoryCopier(IServiceProvider services, IMigrationSourceFactory sourceFactory, IHostApplicationLifetime lifetime, MigrationCopierCoordinator coordinator, ILogger<OptionalCategoryCopier> logger) : BackgroundService
{
    /// <summary>
    /// Asks for another run, to pick up an optional category whose progress row was written since the last one.
    /// </summary>
    public void Wake() => coordinator.SignalResume();

    protected override async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
            await started.Task.WaitAsync(cancellationToken);

            var outcome = await OptionalCategoryCopyRun.Run(services, sourceFactory, coordinator, logger, cancellationToken);

            while (outcome is OptionalCategoryCopyOutcome.Waiting or OptionalCategoryCopyOutcome.Interrupted or OptionalCategoryCopyOutcome.Stopped)
            {
                await coordinator.WaitForResume(cancellationToken);
                outcome = await OptionalCategoryCopyRun.Run(services, sourceFactory, coordinator, logger, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The online migration stopped. ServiceControl remains available. Check migration progress before restarting.");
        }
    }
}
