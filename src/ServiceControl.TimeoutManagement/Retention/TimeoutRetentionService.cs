namespace ServiceControl.TimeoutManagement.Retention;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// Deletes expired history, terminal timeouts, tombstones, operations and endpoint instances, and enforces the parking limits.
/// Hosts share a database, so a host claims the retention lease before each batch and skips the sweep while another holds it.
/// </summary>
sealed class TimeoutRetentionService(
    ITimeoutMaintenanceStore store,
    TimeoutManagementSettings settings,
    TimeProvider timeProvider,
    ILogger<TimeoutRetentionService> logger) : BackgroundService
{
    internal const string LeaseName = "retention";

    protected override async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        using var timer = new PeriodicTimer(settings.RetentionSweepInterval, timeProvider);

        do
        {
            try
            {
                await Sweep(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "The timeout retention sweep failed. It runs again in {Interval}", settings.RetentionSweepInterval);
            }
        } while (await WaitForNext(timer, cancellationToken).ConfigureAwait(false));
    }

    static async Task<bool> WaitForNext(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal async Task Sweep(CancellationToken cancellationToken = default)
    {
        var owner = Owner;
        var leaseDuration = TimeSpan.FromMinutes(2);

        try
        {
            while (true)
            {
                var now = timeProvider.GetUtcNow().UtcDateTime;

                // Taking the lease again extends it, so a long sweep keeps it and a dead host loses it.
                if (!await store.TryAcquireLease(LeaseName, owner, leaseDuration, now, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                var result = await store.RunRetention(new RetentionPolicy
                {
                    NowUtc = now,
                    HistoryRetention = settings.HistoryRetention,
                    TerminalRetention = settings.TerminalRetention,
                    TombstoneRetention = settings.TombstoneRetention,
                    OperationRetention = settings.OperationRetention,
                    InstanceRetention = settings.InstanceRetention,
                    Parking = settings.ParkingLimits,
                    BatchSize = settings.RetentionBatchSize
                }, cancellationToken).ConfigureAwait(false);

                if (result.ParkedDropped > 0)
                {
                    logger.LogError("Parking limits are exceeded, so {Dropped} parked messages were dropped. Their timeout events are lost", result.ParkedDropped);
                }

                logger.LogDebug(
                    "Timeout retention deleted {History} history rows, {Terminal} terminal timeouts, {Tombstones} tombstones, {Operations} operations and {Instances} instances",
                    result.HistoryDeleted, result.TerminalTimeoutsDeleted, result.TombstonesDeleted, result.OperationsDeleted, result.InstancesDeleted);

                if (!result.MoreWork)
                {
                    return;
                }
            }
        }
        finally
        {
            await store.ReleaseLease(LeaseName, owner, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // One value for the life of the host, so a host that renews its own lease is not a stranger to itself.
    static readonly string Owner = Guid.NewGuid().ToString("N");
}
