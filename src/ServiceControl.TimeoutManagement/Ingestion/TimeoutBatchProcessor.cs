namespace ServiceControl.TimeoutManagement.Ingestion;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NServiceBus.Extensibility;
using NServiceBus.Routing;
using NServiceBus.Transport;
using ServiceControl.Infrastructure.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>
/// Turns a batch of received messages into one storage write. Each message is acknowledged as soon as its own outcome is
/// durable, so a later failure in the batch repeats only what is not yet done.
/// </summary>
class TimeoutBatchProcessor(
    ITimeoutManagementStore store,
    IParkedMessageStore parkedStore,
    TimeoutManagementSettings settings,
    TimeProvider timeProvider,
    ILogger<TimeoutBatchProcessor> logger)
{
    public async Task Process(List<MessageContext> batch, IMessageDispatcher dispatcher, string errorQueueAddress, CancellationToken cancellationToken = default)
    {
        var understood = new List<(MessageContext Context, TimeoutEvent Event)>();
        var parked = new List<(MessageContext Context, ParkedMessage Message)>();
        var invalid = new List<(MessageContext Context, string Reason)>();

        foreach (var context in batch)
        {
            switch (TimeoutMessageParser.Parse(context.Headers, context.Body, timeProvider.GetUtcNow().UtcDateTime))
            {
                case ParseResult.Understood u:
                    understood.Add((context, u.Event));
                    break;
                case ParseResult.Park p:
                    parked.Add((context, p.Message));
                    break;
                case ParseResult.Invalid i:
                    invalid.Add((context, i.Reason));
                    break;
                default:
                    throw new InvalidOperationException("Unknown parse result.");
            }
        }

        if (understood.Count > 0)
        {
            await store.Ingest([.. understood.Select(x => x.Event)], cancellationToken).ConfigureAwait(false);
            Complete(understood.Select(x => x.Context));
        }

        foreach (var (context, message) in parked)
        {
            var dropped = await parkedStore.Park(message, settings.ParkingLimits, timeProvider.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);

            logger.LogWarning(
                "Parked a {MessageType} message of protocol {Protocol} from {EndpointName} because {Reason}. The message is replayed when ServiceControl is upgraded to a version that understands it",
                message.MessageType, message.Protocol, message.EndpointName, message.Reason);

            if (dropped > 0)
            {
                logger.LogError("Parking limits are exceeded, so {Dropped} parked messages were dropped. Their timeout events are lost", dropped);
            }

            Complete([context]);
        }

        foreach (var (context, reason) in invalid)
        {
            logger.LogError("A message on the timeout management queue is invalid and goes to the error queue: {Reason}", reason);
            await SendToErrorQueue(dispatcher, errorQueueAddress, context, reason, cancellationToken).ConfigureAwait(false);
            Complete([context]);
        }
    }

    static void Complete(IEnumerable<MessageContext> contexts)
    {
        foreach (var context in contexts)
        {
            _ = context.GetTaskCompletionSource().TrySetResult(true);
        }
    }

    async Task SendToErrorQueue(IMessageDispatcher dispatcher, string errorQueueAddress, MessageContext context, string reason, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(context.Headers)
        {
            ["NServiceBus.ExceptionInfo.ExceptionType"] = typeof(InvalidTimeoutEventException).FullName!,
            ["NServiceBus.ExceptionInfo.Message"] = reason,
            ["NServiceBus.ExceptionInfo.Source"] = "ServiceControl.TimeoutManagement",
            ["NServiceBus.ExceptionInfo.StackTrace"] = string.Empty,
            ["NServiceBus.FailedQ"] = settings.Queue,
            ["NServiceBus.TimeOfFailure"] = timeProvider.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss:ffffff Z"),
            ["NServiceBus.ProcessingEndpoint"] = settings.Queue
        };

        var operation = new TransportOperation(
            new OutgoingMessage(context.NativeMessageId, headers, context.Body),
            new UnicastAddressTag(errorQueueAddress));

        await dispatcher.Dispatch(new TransportOperations(operation), new TransportTransaction(), cancellationToken).ConfigureAwait(false);
    }
}
