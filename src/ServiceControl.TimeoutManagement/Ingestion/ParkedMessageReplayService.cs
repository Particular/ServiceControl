namespace ServiceControl.TimeoutManagement.Ingestion;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// Replays parked messages in the background after the host starts, so a large backlog never delays the host, the primary's API included.
/// The replay and the receiver can run at the same time. A message that this version understands goes
/// through the regular ingestion and leaves the parking table, in the order it was received. A message that still needs a later
/// version stays. Events that arrive late are safe because every event carries a version.
/// </summary>
sealed class ParkedMessageReplayService(
    ITimeoutManagementStore store,
    IParkedMessageStore parkedStore,
    ITimeoutMaintenanceStore maintenanceStore,
    TimeProvider timeProvider,
    ILogger<ParkedMessageReplayService> logger) : BackgroundService
{
    internal const string LeaseName = "parked-replay";
    const int PageSize = 100;

    protected override async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        // Hand control back to the host at once, so not even the first store call runs inside StartAsync.
        await Task.Yield();

        try
        {
            await ReplayUnderLease(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping. What is still parked is replayed at the next start.
        }
        catch (Exception e)
        {
            // A failed replay must not stop the host. The messages stay parked and the next start replays them.
            logger.LogError(e, "Replaying parked timeout messages failed. They stay parked until the next start");
        }
    }

    async Task ReplayUnderLease(CancellationToken cancellationToken)
    {
        var summary = await parkedStore.GetSummary(cancellationToken).ConfigureAwait(false);

        if (summary.Count == 0)
        {
            return;
        }

        var owner = Guid.NewGuid().ToString("N");

        // Another host replays while this one starts, and a message replayed twice is harmless but wasteful.
        if (!await maintenanceStore.TryAcquireLease(LeaseName, owner, TimeSpan.FromMinutes(5), timeProvider.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false))
        {
            logger.LogInformation("Another host replays the {Count} parked messages", summary.Count);
            return;
        }

        try
        {
            await Replay(summary.Count, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await maintenanceStore.ReleaseLease(LeaseName, owner, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal async Task Replay(long parkedCount, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Replaying {Count} parked messages", parkedCount);

        long replayed = 0;
        long stillParked = 0;
        long afterSeq = 0;

        while (true)
        {
            var page = await parkedStore.Get(afterSeq, PageSize, cancellationToken).ConfigureAwait(false);

            if (page.Count == 0)
            {
                break;
            }

            afterSeq = page[^1].Seq;

            var understood = new List<(long Seq, TimeoutEvent Event)>();
            var done = new List<long>();

            foreach (var message in page)
            {
                switch (TimeoutMessageParser.Parse(message.Headers, message.Body, timeProvider.GetUtcNow().UtcDateTime))
                {
                    case ParseResult.Understood u:
                        // The event keeps its original receive time, so retention counts from when ServiceControl first saw it.
                        understood.Add((message.Seq, u.Event with { ReceivedUtc = message.ReceivedUtc }));
                        break;
                    case ParseResult.Park:
                        stillParked++;
                        break;
                    case ParseResult.Invalid invalid:
                        logger.LogError("Dropping parked message {Seq} that cannot be read by any version: {Reason}", message.Seq, invalid.Reason);
                        done.Add(message.Seq);
                        break;
                    default:
                        throw new InvalidOperationException("Unknown parse result.");
                }
            }

            if (understood.Count > 0)
            {
                await store.Ingest([.. understood.Select(x => x.Event)], cancellationToken).ConfigureAwait(false);
                done.AddRange(understood.Select(x => x.Seq));
                replayed += understood.Count;
            }

            if (done.Count > 0)
            {
                await parkedStore.Remove(done, cancellationToken).ConfigureAwait(false);
            }
        }

        logger.LogInformation("Replayed {Replayed} parked messages, {StillParked} stay parked because they need a later version", replayed, stillParked);
    }
}
