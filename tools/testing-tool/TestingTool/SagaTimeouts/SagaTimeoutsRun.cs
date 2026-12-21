using Microsoft.Extensions.Logging;
using NServiceBus;

namespace TestingTool.SagaTimeouts;

/// <summary>What a Quick saga does with its timeout, decided once on the tick after it started.</summary>
public enum QuickTimeoutAction
{
    LeaveAlone,
    Reschedule,
    Cancel
}

/// <summary>
/// One start of the saga timeouts scenario. A tick sends the mutation for the Quick saga of the previous tick, if the
/// chosen action calls for one, then starts the next saga. A tick that comes late is not made up, and the run holds at most
/// one saga to mutate, so a stall never produces a burst. Every send is an ordinary message to the saga endpoint.
/// </summary>
public sealed class SagaTimeoutsRun(
    IMessageSession session,
    string runId,
    Func<QuickTimeoutAction> chooseAction,
    ILogger logger,
    Action? sent = null,
    Action? sendFailed = null)
{
    long lastSequence;
    string? quickToMutate;

    public string RunId { get; } = runId;

    public static string NewRunId(TimeProvider time) => $"run-{time.GetUtcNow():yyyyMMdd-HHmmss}";

    public static string InstanceKey(string runId, long sequence) => $"{runId}-{sequence}";

    /// <summary>Ticks once now and then every <paramref name="interval"/> until <paramref name="ct"/> is canceled.</summary>
    public async Task RunAsync(TimeSpan interval, TimeProvider time, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval, time);
        try
        {
            do
            {
                await TickAsync(ct);
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public async Task TickAsync(CancellationToken ct)
    {
        if (quickToMutate is { } key)
        {
            quickToMutate = null;
            await MutateAsync(key, ct);
        }

        var sequence = ++lastSequence;
        var role = (sequence - 1) % SagaTimeoutsDefaults.ManualEvery == 0 ? ManagedTimeoutRole.Manual : ManagedTimeoutRole.Quick;
        var instanceKey = InstanceKey(RunId, sequence);
        var start = new StartManagedTimeoutSaga
        {
            InstanceKey = instanceKey,
            RunId = RunId,
            Sequence = sequence,
            Role = role,
            Lifetime = role == ManagedTimeoutRole.Manual ? SagaTimeoutsDefaults.ManualLifetime : SagaTimeoutsDefaults.QuickLifetime
        };

        if (!await SendAsync(start, ct))
        {
            return;
        }

        logger.LogInformation("Started saga {InstanceKey} ({Role}), timeout due in {Lifetime}", instanceKey, role, start.Lifetime);
        if (role == ManagedTimeoutRole.Quick)
        {
            quickToMutate = instanceKey;
        }
    }

    async Task MutateAsync(string instanceKey, CancellationToken ct)
    {
        switch (chooseAction())
        {
            case QuickTimeoutAction.Reschedule:
                if (await SendAsync(new RescheduleManagedTimeout { InstanceKey = instanceKey, Delay = SagaTimeoutsDefaults.RescheduleDelay }, ct))
                {
                    logger.LogInformation("Asked saga {InstanceKey} to reschedule its timeout to {Delay} from now", instanceKey, SagaTimeoutsDefaults.RescheduleDelay);
                }

                break;
            case QuickTimeoutAction.Cancel:
                if (await SendAsync(new CancelManagedTimeout { InstanceKey = instanceKey }, ct))
                {
                    logger.LogInformation("Asked saga {InstanceKey} to cancel its timeout", instanceKey);
                }

                break;
            default:
                logger.LogInformation("Leaving the timeout of saga {InstanceKey} alone", instanceKey);
                break;
        }
    }

    async Task<bool> SendAsync(object message, CancellationToken ct)
    {
        var options = new SendOptions();
        options.RouteToThisEndpoint();

        try
        {
            await session.Send(message, options, ct);
            sent?.Invoke();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sendFailed?.Invoke();
            logger.LogWarning(ex, "Send of {MessageType} failed", message.GetType().Name);
            return false;
        }
    }
}
