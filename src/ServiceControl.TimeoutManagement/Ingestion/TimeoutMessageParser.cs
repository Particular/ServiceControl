namespace ServiceControl.TimeoutManagement.Ingestion;

using System;
using System.Collections.Generic;
using System.Text.Json;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Protocol;
using static ServiceControl.TimeoutManagement.Protocol.SagaTimeoutsProtocol;

/// <summary>What the protocol check decided about one received message.</summary>
abstract record ParseResult
{
    /// <summary>The message is understood and applies to storage.</summary>
    public sealed record Understood(TimeoutEvent Event) : ParseResult;

    /// <summary>The message needs a later ServiceControl. It is stored raw and acknowledged.</summary>
    public sealed record Park(ParkedMessage Message) : ParseResult;

    /// <summary>The message cannot be understood by any version. It goes to the error queue.</summary>
    public sealed record Invalid(string Reason) : ParseResult;
}

/// <summary>
/// Applies the protocol checks of the endpoint-ahead-of-ServiceControl table: no header is invalid, an unknown protocol
/// or major version and an unknown message type of a known major are parked, and everything else is deserialized.
/// A later minor version of a known type is processed, and the fields it adds are ignored.
/// </summary>
static class TimeoutMessageParser
{
    public static ParseResult Parse(IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> body, DateTime receivedUtc)
    {
        if (!headers.TryGetValue(Headers.Protocol, out var protocolHeader) || string.IsNullOrWhiteSpace(protocolHeader))
        {
            return new ParseResult.Invalid($"The message has no {Headers.Protocol} header.");
        }

        headers.TryGetValue(Headers.EnclosedMessageTypes, out var enclosedTypes);
        var messageType = FirstType(enclosedTypes);

        if (!TryParse(protocolHeader, out var protocolName, out var version))
        {
            return Park(ParkReason.UnknownProtocol, protocolHeader, default, messageType, headers, body, receivedUtc);
        }

        if (protocolName != Name)
        {
            return Park(ParkReason.UnknownProtocol, protocolHeader, version, messageType, headers, body, receivedUtc);
        }

        if (!SupportsMajor(version.Major))
        {
            return Park(ParkReason.UnknownMajorVersion, protocolHeader, version, messageType, headers, body, receivedUtc);
        }

        if (messageType is null || !IsKnownEvent(messageType))
        {
            return Park(ParkReason.UnknownMessageType, protocolHeader, version, messageType, headers, body, receivedUtc);
        }

        try
        {
            return new ParseResult.Understood(Map(messageType, body.Span, version, receivedUtc));
        }
        catch (JsonException e)
        {
            return new ParseResult.Invalid($"The body of {messageType} cannot be read: {e.Message}");
        }
        catch (InvalidTimeoutEventException e)
        {
            return new ParseResult.Invalid(e.Message);
        }
    }

    static bool IsKnownEvent(string messageType) => messageType is
        WireNames.TimeoutRequested or WireNames.TimeoutRescheduled or WireNames.TimeoutCanceled or WireNames.TimeoutTriggered
        or WireNames.TimeoutChangeRejected or WireNames.SagaCompleted or WireNames.EndpointStarted;

    static string? FirstType(string? enclosedTypes)
    {
        if (string.IsNullOrWhiteSpace(enclosedTypes))
        {
            return null;
        }

        var end = enclosedTypes.IndexOf(';');
        return (end < 0 ? enclosedTypes : enclosedTypes[..end]).Trim();
    }

    static ParseResult Park(ParkReason reason, string protocolHeader, ProtocolVersion version, string? messageType, IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> body, DateTime receivedUtc)
    {
        var (endpointName, hostId, sentUtc) = ReadSender(body.Span);

        return new ParseResult.Park(new ParkedMessage
        {
            ReceivedUtc = receivedUtc,
            Reason = reason,
            Protocol = Truncate(protocolHeader, TimeoutFieldLimits.Protocol),
            MessageType = messageType is null ? null : Truncate(messageType, TimeoutFieldLimits.Name),
            EndpointName = endpointName,
            HostId = hostId,
            SentUtc = sentUtc,
            ProtocolMajor = version.Major,
            ProtocolMinor = version.Minor,
            Headers = headers,
            Body = body.ToArray()
        });
    }

    /// <summary>Reads what identifies the sender from a message of a version this build does not understand. Whatever it cannot read stays null.</summary>
    static (string? EndpointName, string? HostId, DateTime? SentUtc) ReadSender(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            string? Read(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

            var endpoint = Read("endpointName");
            var host = Read("hostId");
            DateTime? sent = root.TryGetProperty("sentUtc", out var s) && s.TryGetDateTimeOffset(out var parsed) ? parsed.UtcDateTime : null;

            return (endpoint is { Length: <= TimeoutFieldLimits.Name } ? endpoint : null, host is { Length: <= TimeoutFieldLimits.Id } ? host : null, sent);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    static TimeoutEvent Map(string messageType, ReadOnlySpan<byte> body, ProtocolVersion version, DateTime receivedUtc)
    {
        var context = SagaTimeoutsJsonContext.Default;

        switch (messageType)
        {
            case WireNames.TimeoutRequested:
                {
                    var m = JsonSerializer.Deserialize(body, context.WireTimeoutRequested) ?? throw Empty();
                    return Common(m, TimeoutEventType.Requested, version, receivedUtc) with
                    {
                        TimeoutType = Limit(m.TimeoutType, TimeoutFieldLimits.Name, "timeoutType"),
                        DueUtc = m.DueUtc.UtcDateTime,
                        TimeoutMessageId = Limit(m.TimeoutMessageId, TimeoutFieldLimits.Id, "timeoutMessageId"),
                        CorrelationValue = LimitOptional(m.CorrelationValue, TimeoutFieldLimits.CorrelationValue, "correlationValue"),
                        Payload = Payload(m.Payload)
                    };
                }
            case WireNames.TimeoutRescheduled:
                {
                    var m = JsonSerializer.Deserialize(body, context.WireTimeoutRescheduled) ?? throw Empty();
                    return Common(m, TimeoutEventType.Rescheduled, version, receivedUtc) with
                    {
                        TimeoutType = Limit(m.TimeoutType, TimeoutFieldLimits.Name, "timeoutType"),
                        DueUtc = m.DueUtc.UtcDateTime,
                        TimeoutMessageId = Limit(m.TimeoutMessageId, TimeoutFieldLimits.Id, "timeoutMessageId"),
                        Payload = Payload(m.Payload)
                    };
                }
            case WireNames.TimeoutCanceled:
                return Common(JsonSerializer.Deserialize(body, context.WireTimeoutCanceled) ?? throw Empty(), TimeoutEventType.Canceled, version, receivedUtc);
            case WireNames.TimeoutTriggered:
                return Common(JsonSerializer.Deserialize(body, context.WireTimeoutTriggered) ?? throw Empty(), TimeoutEventType.Triggered, version, receivedUtc);
            case WireNames.TimeoutChangeRejected:
                {
                    var m = JsonSerializer.Deserialize(body, context.WireTimeoutChangeRejected) ?? throw Empty();
                    return Common(m, TimeoutEventType.ChangeRejected, version, receivedUtc) with
                    {
                        Reason = Limit(m.Reason, TimeoutFieldLimits.Reason, "reason"),
                        RequestedChange = Limit(m.RequestedChange, TimeoutFieldLimits.Reason, "requestedChange")
                    };
                }
            case WireNames.SagaCompleted:
                {
                    var m = JsonSerializer.Deserialize(body, context.WireSagaCompleted) ?? throw Empty();
                    return new TimeoutEvent
                    {
                        EventType = TimeoutEventType.SagaCompleted,
                        EndpointName = Limit(m.EndpointName, TimeoutFieldLimits.Name, "endpointName"),
                        HostId = Limit(m.HostId, TimeoutFieldLimits.Id, "hostId"),
                        SagaType = Limit(m.SagaType, TimeoutFieldLimits.Name, "sagaType"),
                        SagaId = Limit(m.SagaId, TimeoutFieldLimits.Id, "sagaId"),
                        SentUtc = m.SentUtc.UtcDateTime,
                        ProtocolMajor = version.Major,
                        ProtocolMinor = version.Minor,
                        ReceivedUtc = receivedUtc
                    };
                }
            case WireNames.EndpointStarted:
                {
                    var m = JsonSerializer.Deserialize(body, context.WireEndpointStarted) ?? throw Empty();

                    // The version the instance runs now is in the body. The header says the same, but the body is what the endpoint reports about itself.
                    var reported = TryParse(m.Protocol, out var name, out var reportedVersion) && name == Name ? reportedVersion : version;

                    return new TimeoutEvent
                    {
                        EventType = TimeoutEventType.EndpointStarted,
                        EndpointName = Limit(m.EndpointName, TimeoutFieldLimits.Name, "endpointName"),
                        HostId = Limit(m.HostId, TimeoutFieldLimits.Id, "hostId"),
                        SentUtc = m.SentUtc.UtcDateTime,
                        ControlCommands = m.ControlCommands ?? true,
                        ProtocolMajor = reported.Major,
                        ProtocolMinor = reported.Minor,
                        ReceivedUtc = receivedUtc
                    };
                }
            default:
                throw new InvalidTimeoutEventException($"{messageType} is not a timeout event.");
        }
    }

    static TimeoutEvent Common(WireTimeoutEvent m, TimeoutEventType type, ProtocolVersion version, DateTime receivedUtc)
    {
        // A rejection reports the stored version when the endpoint knows it and 0 when it does not, for example for a timeout it cannot find
        // (contract 2.2). The version of a rejection never takes part in ordering, so 0 is accepted there and only there.
        var rejection = type == TimeoutEventType.ChangeRejected;

        if (m.Version < (rejection ? 0 : 1))
        {
            throw new InvalidTimeoutEventException(rejection ? "The version of a rejection is not negative." : "The version of a timeout starts at 1.");
        }

        // An endpoint that rejects a change may not know the saga, so what describes the saga is optional on a rejection.
        return new TimeoutEvent
        {
            EventType = type,
            TimeoutId = Limit(m.TimeoutId, TimeoutFieldLimits.Id, "timeoutId"),
            Version = m.Version,
            EndpointName = Limit(m.EndpointName, TimeoutFieldLimits.Name, "endpointName"),
            HostId = rejection ? LimitOptional(m.HostId, TimeoutFieldLimits.Id, "hostId") : Limit(m.HostId, TimeoutFieldLimits.Id, "hostId"),
            SagaType = rejection ? LimitOptional(m.SagaType, TimeoutFieldLimits.Name, "sagaType") : Limit(m.SagaType, TimeoutFieldLimits.Name, "sagaType"),
            SagaId = rejection ? LimitOptional(m.SagaId, TimeoutFieldLimits.Id, "sagaId") : Limit(m.SagaId, TimeoutFieldLimits.Id, "sagaId"),
            SentUtc = m.SentUtc.UtcDateTime,
            ControlQueue = LimitOptional(m.ControlQueue, TimeoutFieldLimits.Queue, "controlQueue"),
            ControlCommands = m.ControlCommands ?? true,
            Routing = LimitOptional(m.Routing, TimeoutFieldLimits.Routing, "routing"),
            OperationId = LimitOptional(m.OperationId, TimeoutFieldLimits.Id, "operationId"),
            ProtocolMajor = version.Major,
            ProtocolMinor = version.Minor,
            ReceivedUtc = receivedUtc
        };
    }

    static TimeoutPayload Payload(WirePayload payload) =>
        new(Limit(payload.ContentType, TimeoutFieldLimits.ContentType, "payload.contentType"), payload.Bytes);

    static string Limit(string? value, int max, string name)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new InvalidTimeoutEventException($"{name} requires a value.");
        }

        return value.Length > max ? throw new InvalidTimeoutEventException($"{name} is longer than {max} characters.") : value;
    }

    static string? LimitOptional(string? value, int max, string name) => string.IsNullOrEmpty(value) ? null : Limit(value, max, name);

    static JsonException Empty() => new("The body is empty.");
}

sealed class InvalidTimeoutEventException(string message) : Exception(message);
