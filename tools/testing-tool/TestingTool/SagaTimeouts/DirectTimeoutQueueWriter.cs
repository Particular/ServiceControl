using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using NServiceBus;
using NServiceBus.Extensibility;
using TestingTool.Auditing;
using TestingTool.Contracts;

namespace TestingTool.SagaTimeouts;

/// <summary>
/// The timeout-queue counterpart of <see cref="DirectErrorQueueWriter"/>: writes the protocol events of whole timeout lifecycles to
/// the timeout ingestion queue that ServiceControl advertises as <c>TimeoutManagementQueue</c> in <c>/api/connection</c>, so the
/// timeout database takes the same inserts and updates that real endpoints cause. The rate is lifecycles per second, and every
/// lifecycle is <see cref="SagaTimeoutLoadMessageFactory.EventsPerLifecycle"/> wire events.
/// </summary>
public sealed class DirectTimeoutQueueWriter
{
    readonly IMessageSession session;
    readonly ServiceControlClient serviceControl;
    readonly SagaTimeoutLoadMessageFactory factory;
    readonly ILogger<DirectTimeoutQueueWriter> logger;
    readonly Counter<long> eventsCounter;
    readonly TimeSpan eventSpacing;

    TimeoutLoadRun? run;
    long eventsWritten;
    long eventsFailed;

    public DirectTimeoutQueueWriter(
        IMessageSession session,
        ServiceControlClient serviceControl,
        SagaTimeoutLoadMessageFactory factory,
        SelectedTransport transport,
        Meter meter,
        ILogger<DirectTimeoutQueueWriter> logger)
    {
        this.session = session;
        this.serviceControl = serviceControl;
        this.factory = factory;
        this.logger = logger;
        eventSpacing = transport.SupportsDelayedDelivery ? TimeSpan.FromSeconds(10) : TimeSpan.Zero;
        eventsCounter = meter.CreateCounter<long>("bypass_timeout_events_written_total");
    }

    public bool IsRunning => Volatile.Read(ref run) is not null;

    /// <summary>
    /// Starts writing timeout lifecycles to the timeout ingestion queue. Returns the error to show the user, or null when the run
    /// started. It fails without writing anything when ServiceControl cannot be read or advertises no <c>TimeoutManagementQueue</c>.
    /// </summary>
    public async Task<string?> TryStartAsync(double rate, TimeSpan? duration, int? parallelism, CancellationToken ct)
    {
        if (rate <= 0)
        {
            return "Rate must be greater than 0";
        }

        string connectionDetails;
        try
        {
            connectionDetails = await serviceControl.GetConnectionDetailsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"The saga timeout load could not read /api/connection from ServiceControl at {serviceControl.BaseUrl}: {ex.Message}";
        }

        if (SagaTimeoutsSetup.FindTimeoutManagementQueue(connectionDetails) is not { } queue)
        {
            return SagaTimeoutsSetup.MissingTimeoutManagementError(serviceControl.BaseUrl);
        }

        var workerCount = parallelism is { } p and > 0 ? p : Environment.ProcessorCount;
        var newRun = new TimeoutLoadRun(rate, workerCount, duration, queue);

        // Build the workers before publishing the run, so Stop() can never take a run whose loops are still unset.
        var token = newRun.Cts.Token;
        var loops = new Task[workerCount];
        newRun.Loops = loops;

        if (Interlocked.CompareExchange(ref run, newRun, null) is not null)
        {
            newRun.Cts.Dispose();
            return "Timeout writer is already running — stop it first";
        }

        for (var i = 0; i < workerCount; i++)
        {
            var workerIndex = i;
            loops[i] = Task.Run(() => WriteLoop(newRun, workerIndex, token));
        }

        _ = Task.WhenAll(loops).ContinueWith(t => OnRunCompleted(newRun, t), TaskScheduler.Default);

        logger.LogInformation("Started timeout writer at {Rate:F1} lifecycles/s{Duration} across {Workers} workers, writing to {Queue}",
            rate, duration is null ? "" : $" for {duration.Value}", workerCount, queue);
        return null;
    }

    public void Stop()
    {
        var current = Interlocked.Exchange(ref run, null);
        if (current is null)
        {
            return;
        }

        current.Cts.Cancel();

        try
        {
            if (current.Loops is { } loops)
            {
                Task.WaitAll(loops, TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            // Loops were cancelled or timed out, which is expected during stop.
        }

        current.Cts.Dispose();

        logger.LogInformation("Stopped timeout writer: {Lifecycles} lifecycles this run, {Events} events written and {Failed} failed in total",
            current.Written, EventsWritten, EventsFailed);
    }

    public long EventsWritten => Interlocked.Read(ref eventsWritten);

    public long EventsFailed => Interlocked.Read(ref eventsFailed);

    public TimeoutBypassStatus GetStatus()
    {
        var current = Volatile.Read(ref run);
        return new()
        {
            Running = current is not null,
            Rate = current?.Rate ?? 0,
            AchievedRate = Math.Round(current?.AchievedRate ?? 0, 1),
            EventsWritten = EventsWritten,
            EventsFailed = EventsFailed,
            StartedAt = current?.StartedAt.ToString("O")
        };
    }

    void OnRunCompleted(TimeoutLoadRun completed, Task workers)
    {
        if (workers.Exception is { } ex)
        {
            logger.LogError(ex.Flatten(), "Timeout writer crashed");
        }

        if (Interlocked.CompareExchange(ref run, null, completed) == completed)
        {
            completed.Cts.Dispose();
            logger.LogInformation("Timeout writer finished: {Lifecycles} lifecycles written this run, {Failed} events failed in total",
                completed.Written, EventsFailed);
        }
    }

    async Task WriteLoop(TimeoutLoadRun current, int workerIndex, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(current.WorkerTick);

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                while (!ct.IsCancellationRequested && current.TryClaim(out var sequence))
                {
                    var lifecycleWritten = true;
                    var delay = TimeSpan.Zero;
                    foreach (var payload in factory.CreateLifecycle(current.Salt, sequence))
                    {
                        if (!await Write(current, payload, sequence, workerIndex, delay, ct))
                        {
                            // The rest of this lifecycle is dropped so a later event never lands without its request.
                            lifecycleWritten = false;
                            break;
                        }

                        delay += eventSpacing;
                    }

                    if (lifecycleWritten)
                    {
                        current.IncrementWritten();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    async Task<bool> Write(TimeoutLoadRun current, RawAuditPayload payload, long sequence, int workerIndex, TimeSpan delay, CancellationToken ct)
    {
        var sendOptions = new SendOptions();
        sendOptions.SetDestination(current.Queue);
        sendOptions.GetExtensions().Set(payload);
        if (delay > TimeSpan.Zero)
        {
            sendOptions.DelayDeliveryWith(delay);
        }

        try
        {
            // The carrier is replaced by RawAuditPayloadBehavior, which the audit writer uses the same way.
            await session.Send(new AuditEnvelope { Sequence = sequence }, sendOptions, ct);
            Interlocked.Increment(ref eventsWritten);
            eventsCounter.Add(1);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A transport timeout surfaces as TaskCanceledException; unfiltered it would silently retire the worker.
            Interlocked.Increment(ref eventsFailed);
            logger.LogWarning(ex, "Timeout send failed on worker {Worker} lifecycle {Sequence} event {EventType}",
                workerIndex, sequence, payload.Headers[Headers.EnclosedMessageTypes]);
            return false;
        }
    }
}

/// <summary>Adds the target queue and the salt to the shared run state.</summary>
internal sealed class TimeoutLoadRun(double rate, int workerCount, TimeSpan? duration, string queue) : LoadRun(rate, workerCount, duration)
{
    public string Queue { get; } = queue;

    /// <summary>Distinguishes one run's timeout ids from the next, since claims restart at 1.</summary>
    public long Salt => StartedAt.Ticks;
}
