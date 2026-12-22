namespace ServiceControl.TimeoutManagement.Commands;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NServiceBus.Routing;
using NServiceBus.Transport;
using ServiceControl.TimeoutManagement.Ingestion;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Protocol;
using static ServiceControl.TimeoutManagement.Protocol.SagaTimeoutsProtocol;

public enum CommandOutcome
{
    Accepted,
    NotFound,
    VersionMismatch,
    NotPending,
    OperationPending,
    EndpointProtocolUnknown,
    ProtocolUnsupported,
    ControlCommandsUnsupported,
    NotAvailable
}

public static class ManageReasons
{
    public const string ControlCommandsUnsupported = "This endpoint's persistence does not support remote changes";
}

public sealed record CommandResult(CommandOutcome Outcome, string? OperationId = null, long? StoredVersion = null, string? Detail = null);

public sealed record RescheduleRequest(long ExpectedVersion, DateTime DueUtc, TimeoutPayload? Payload);

/// <summary>
/// Turns an operator request into an operation record and a control command. The command is built from the wire contract of the
/// protocol major of the endpoint and checked against the lowest version of its instances before anything is sent.
/// </summary>
public class TimeoutCommandService(
    ITimeoutManagementStore store,
    TimeoutIngestionState ingestionState,
    TimeoutManagementSettings settings,
    TimeProvider timeProvider,
    ILogger<TimeoutCommandService> logger)
{
    public Task<CommandResult> Reschedule(string timeoutId, RescheduleRequest request, CancellationToken cancellationToken = default) =>
        Execute(timeoutId, request.ExpectedVersion, TimeoutOperationKind.Reschedule, request.DueUtc, request.Payload, cancellationToken);

    public Task<CommandResult> Trigger(string timeoutId, long expectedVersion, CancellationToken cancellationToken = default) =>
        Execute(timeoutId, expectedVersion, TimeoutOperationKind.Trigger, timeProvider.GetUtcNow().UtcDateTime, null, cancellationToken);

    public Task<CommandResult> Cancel(string timeoutId, long expectedVersion, CancellationToken cancellationToken = default) =>
        Execute(timeoutId, expectedVersion, TimeoutOperationKind.Cancel, null, null, cancellationToken);

    async Task<CommandResult> Execute(string timeoutId, long expectedVersion, TimeoutOperationKind kind, DateTime? dueUtc, TimeoutPayload? payload, CancellationToken cancellationToken)
    {
        var dispatcher = ingestionState.Dispatcher;
        if (dispatcher is null)
        {
            return new CommandResult(CommandOutcome.NotAvailable, Detail: "The timeout queue is not available yet.");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var current = await store.Get(timeoutId, settings.OverdueGracePeriod, now, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return new CommandResult(CommandOutcome.NotFound);
        }

        if (!current.Summary.ControlCommands)
        {
            return new CommandResult(CommandOutcome.ControlCommandsUnsupported, Detail: ManageReasons.ControlCommandsUnsupported);
        }

        var support = await CheckProtocol(current.Summary.EndpointName, kind, payload is not null, cancellationToken).ConfigureAwait(false);
        if (support is not null)
        {
            return support;
        }

        var operationId = Guid.NewGuid().ToString("N");
        var start = await store.StartOperation(new StartOperationRequest
        {
            OperationId = operationId,
            TimeoutId = timeoutId,
            ExpectedVersion = expectedVersion,
            Kind = kind,
            DueUtc = dueUtc,
            NowUtc = now,
            PendingOperationTimeout = settings.PendingOperationTimeout
        }, cancellationToken).ConfigureAwait(false);

        switch (start.Outcome)
        {
            case StartOperationOutcome.Started:
                break;
            case StartOperationOutcome.NotFound:
                return new CommandResult(CommandOutcome.NotFound);
            case StartOperationOutcome.VersionMismatch:
                return new CommandResult(CommandOutcome.VersionMismatch, StoredVersion: start.StoredVersion);
            case StartOperationOutcome.NotPending:
                return new CommandResult(CommandOutcome.NotPending, StoredVersion: start.StoredVersion);
            case StartOperationOutcome.OperationPending:
                return new CommandResult(CommandOutcome.OperationPending, StoredVersion: start.StoredVersion);
            default:
                throw new InvalidOperationException($"Unknown outcome {start.Outcome}.");
        }

        var timeout = start.Timeout!;
        if (string.IsNullOrEmpty(timeout.Summary.ControlQueue))
        {
            await store.RejectOperation(operationId, "controlQueueUnknown", now, cancellationToken).ConfigureAwait(false);
            return new CommandResult(CommandOutcome.ProtocolUnsupported, Detail: "The endpoint did not report a control queue.");
        }

        try
        {
            var message = BuildCommand(timeout, operationId, kind, expectedVersion, dueUtc, payload);
            await dispatcher.Dispatch(
                new TransportOperations(new TransportOperation(message, new UnicastAddressTag(timeout.Summary.ControlQueue))),
                new TransportTransaction(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Sending the {Kind} command for timeout {TimeoutId} to {ControlQueue} failed", kind, timeoutId, timeout.Summary.ControlQueue);
            await store.RejectOperation(operationId, "dispatchFailed", now, CancellationToken.None).ConfigureAwait(false);
            return new CommandResult(CommandOutcome.NotAvailable, operationId, Detail: "The command could not be sent to the endpoint.");
        }

        return new CommandResult(CommandOutcome.Accepted, operationId);
    }

    /// <summary>Whether the lowest version of the endpoint's instances can take the action. Null means it can.</summary>
    internal async Task<CommandResult?> CheckProtocol(string endpointName, TimeoutOperationKind kind, bool withPayload, CancellationToken cancellationToken = default)
    {
        var info = await store.GetEndpointProtocol(endpointName, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return new CommandResult(CommandOutcome.EndpointProtocolUnknown, Detail: "ServiceControl has not seen which protocol version the endpoint speaks.");
        }

        if (!info.ControlCommands)
        {
            return new CommandResult(CommandOutcome.ControlCommandsUnsupported, Detail: ManageReasons.ControlCommandsUnsupported);
        }

        return Unsupported(new ProtocolVersion(info.Major, info.Minor), kind, withPayload);
    }

    internal static CommandResult? Unsupported(ProtocolVersion endpoint, TimeoutOperationKind kind, bool withPayload)
    {
        var feature = kind == TimeoutOperationKind.Cancel
            ? ProtocolFeature.Cancel
            : withPayload ? ProtocolFeature.RescheduleWithPayload : ProtocolFeature.Reschedule;

        return feature.IsSupportedBy(endpoint)
            ? null
            : new CommandResult(CommandOutcome.ProtocolUnsupported, Detail: $"The endpoint speaks {Format(endpoint)} and needs {feature.IntroducedIn} for {feature.Name}. Upgrade the endpoint.");
    }

    static string Format(ProtocolVersion version) => SagaTimeoutsProtocol.Format(version);

    internal static OutgoingMessage BuildCommand(TimeoutDetails timeout, string operationId, TimeoutOperationKind kind, long expectedVersion, DateTime? dueUtc, TimeoutPayload? payload)
    {
        var summary = timeout.Summary;
        var context = SagaTimeoutsJsonContext.Default;

        string messageType;
        byte[] body;

        if (kind == TimeoutOperationKind.Cancel)
        {
            messageType = WireNames.CancelTimeout;
            body = JsonSerializer.SerializeToUtf8Bytes(new WireCancelTimeout
            {
                OperationId = operationId,
                SagaType = summary.SagaType ?? string.Empty,
                SagaId = summary.SagaId ?? string.Empty,
                TimeoutId = summary.TimeoutId,
                ExpectedVersion = expectedVersion
            }, context.WireCancelTimeout);
        }
        else
        {
            messageType = WireNames.RescheduleTimeout;
            body = JsonSerializer.SerializeToUtf8Bytes(new WireRescheduleTimeout
            {
                OperationId = operationId,
                SagaType = summary.SagaType ?? string.Empty,
                SagaId = summary.SagaId ?? string.Empty,
                TimeoutId = summary.TimeoutId,
                ExpectedVersion = expectedVersion,
                DueUtc = new DateTimeOffset(DateTime.SpecifyKind(dueUtc!.Value, DateTimeKind.Utc)),
                Payload = payload is null ? null : new WirePayload { ContentType = payload.ContentType, Bytes = payload.Bytes }
            }, context.WireRescheduleTimeout);
        }

        // The message id is also a header, so a redelivered command keeps it and the endpoint's outbox can deduplicate it.
        var messageId = Guid.NewGuid().ToString();
        var headers = BuildHeaders(messageType, timeout.Routing);
        headers[Headers.MessageId] = messageId;
        return new OutgoingMessage(messageId, headers, body);
    }

    internal static Dictionary<string, string> BuildHeaders(string messageType, string? routing)
    {
        var headers = new Dictionary<string, string>
        {
            [Headers.Protocol] = Format(Latest),
            [Headers.InfrastructureMessage] = "true",
            [Headers.EnclosedMessageTypes] = messageType,
            [Headers.ContentType] = ControlContentType
        };

        if (!string.IsNullOrEmpty(routing))
        {
            headers[Headers.Routing] = routing;
        }

        return headers;
    }
}
