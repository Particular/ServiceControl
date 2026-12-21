#if SAGA_TIMEOUTS_FEATURE
using Microsoft.Extensions.Logging;
using NServiceBus;

namespace TestingTool.SagaTimeouts;

/// <summary>
/// One saga instance with one managed timeout. It stores the timeout ID that <c>ScheduleTimeout</c> returns and changes the
/// timeout itself when the scenario sends a correlated message. Canceling a timeout does not complete the saga, so a canceled
/// instance leaves its row in the saga database.
/// </summary>
[Saga]
public sealed class ManagedTimeoutSaga(ILogger<ManagedTimeoutSaga> logger) : Saga<ManagedTimeoutSagaData>,
    IAmStartedByMessages<StartManagedTimeoutSaga>,
    IHandleMessages<RescheduleManagedTimeout>,
    IHandleMessages<CancelManagedTimeout>,
    IHandleTimeouts<ManualTimeout>,
    IHandleTimeouts<QuickTimeout>
{
    public async Task Handle(StartManagedTimeoutSaga message, IMessageHandlerContext context)
    {
        if (Data.TimeoutId is not null)
        {
            return;
        }

        Data.RunId = message.RunId;
        Data.Sequence = message.Sequence;
        Data.Role = message.Role;
        Data.TimeoutId = message.Role == ManagedTimeoutRole.Manual
            ? await ScheduleTimeout(context, message.Lifetime, new ManualTimeout { RunId = message.RunId, Sequence = message.Sequence })
            : await ScheduleTimeout(context, message.Lifetime, new QuickTimeout { RunId = message.RunId, Sequence = message.Sequence });
        logger.LogInformation("Saga {InstanceKey} scheduled timeout {TimeoutId} due in {Lifetime}", Data.InstanceKey, Data.TimeoutId, message.Lifetime);
    }

    public async Task Handle(RescheduleManagedTimeout message, IMessageHandlerContext context)
    {
        if (Data.TimeoutId is null)
        {
            return;
        }

        await RescheduleTimeout(Data.TimeoutId, DateTimeOffset.UtcNow + message.Delay, context.CancellationToken);
        logger.LogInformation("Saga {InstanceKey} rescheduled timeout {TimeoutId} to {Delay} from now", Data.InstanceKey, Data.TimeoutId, message.Delay);
    }

    public async Task Handle(CancelManagedTimeout message, IMessageHandlerContext context)
    {
        if (Data.TimeoutId is null)
        {
            return;
        }

        await CancelTimeout(Data.TimeoutId, context.CancellationToken);
        logger.LogInformation("Saga {InstanceKey} canceled timeout {TimeoutId}", Data.InstanceKey, Data.TimeoutId);
    }

    public Task Timeout(ManualTimeout state, IMessageHandlerContext context) => Fired(state.Role);

    public Task Timeout(QuickTimeout state, IMessageHandlerContext context) => Fired(state.Role);

    Task Fired(ManagedTimeoutRole role)
    {
        logger.LogInformation("Saga {InstanceKey} ({Role}) timeout {TimeoutId} fired", Data.InstanceKey, role, Data.TimeoutId);
        MarkAsComplete();
        return Task.CompletedTask;
    }

    protected override void ConfigureHowToFindSaga(SagaPropertyMapper<ManagedTimeoutSagaData> mapper) => mapper
        .MapSaga(saga => saga.InstanceKey)
        .ToMessage<StartManagedTimeoutSaga>(message => message.InstanceKey)
        .ToMessage<RescheduleManagedTimeout>(message => message.InstanceKey)
        .ToMessage<CancelManagedTimeout>(message => message.InstanceKey);
}

public class ManagedTimeoutSagaData : ContainSagaData
{
    public string InstanceKey { get; set; } = "";
    public string RunId { get; set; } = "";
    public long Sequence { get; set; }
    public ManagedTimeoutRole Role { get; set; }
    public string? TimeoutId { get; set; }
}
#endif
