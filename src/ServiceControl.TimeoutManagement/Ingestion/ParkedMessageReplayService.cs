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
/// Replays parked messages when the host starts, before the receiver does. A message that this version understands goes
/// through the regular ingestion and leaves the parking table, in the order it was received. A message that still needs a later
/// version stays. Events replayed after newer ones are safe because every event carries a version, and a request that is older than the finished
/// state that retention kept for it meets that state. Retention keeps that state for at most the parking age. A page is applied and removed in one transaction,
/// so a message that retention dropped in the meantime is not applied.
/// </summary>
sealed class ParkedMessageReplayService(
    IParkedMessageStore parkedStore,
    ITimeoutMaintenanceStore maintenanceStore,
    TimeProvider timeProvider,
    ILogger<ParkedMessageReplayService> logger) : IHostedService
{
    internal const string LeaseName = "parked-replay";
    const int PageSize = 100;

    public async Task StartAsync(CancellationToken cancellationToken = default)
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

    public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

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

            var understood = new List<(long Seq, TimeoutEvent Event)>();
            var invalid = new List<(long Seq, string Reason)>();
            var needLaterVersion = 0;

            foreach (var message in page)
            {
                switch (TimeoutMessageParser.Parse(message.Headers, message.Body, timeProvider.GetUtcNow().UtcDateTime))
                {
                    case ParseResult.Understood u:
                        // The event keeps its original receive time, so retention counts from when ServiceControl first saw it.
                        understood.Add((message.Seq, u.Event with { ReceivedUtc = message.ReceivedUtc }));
                        break;
                    case ParseResult.Park:
                        needLaterVersion++;
                        break;
                    case ParseResult.Invalid i:
                        invalid.Add((message.Seq, i.Reason));
                        break;
                    default:
                        throw new InvalidOperationException("Unknown parse result.");
                }
            }

            // The page is applied and removed in one transaction. A message that a parking limit dropped after the page was read is not applied,
            // because retention may have deleted the finished state that would have made it harmless. The page is read again without it.
            if (understood.Count > 0
                && !await parkedStore.IngestParked([.. understood.Select(x => x.Seq)], [.. understood.Select(x => x.Event)], cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            replayed += understood.Count;
            stillParked += needLaterVersion;
            afterSeq = page[^1].Seq;

            foreach (var (seq, reason) in invalid)
            {
                logger.LogError("Dropping parked message {Seq} that cannot be read by any version: {Reason}", seq, reason);
            }

            if (invalid.Count > 0)
            {
                await parkedStore.Remove([.. invalid.Select(x => x.Seq)], cancellationToken).ConfigureAwait(false);
            }
        }

        logger.LogInformation("Replayed {Replayed} parked messages, {StillParked} stay parked because they need a later version", replayed, stillParked);
    }
}
