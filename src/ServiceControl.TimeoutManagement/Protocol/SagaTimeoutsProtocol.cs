namespace ServiceControl.TimeoutManagement.Protocol;

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

/// <summary>Names and rules of the saga timeouts protocol. See the shared contracts, sections 1 to 3.</summary>
public static class SagaTimeoutsProtocol
{
    public const string Name = "saga-timeouts";

    public static class Headers
    {
        public const string Protocol = "NServiceBus.SagaTimeouts.Protocol";
        public const string TimeoutId = "NServiceBus.SagaTimeouts.TimeoutId";
        public const string TimeoutMessageId = "NServiceBus.SagaTimeouts.MessageId";
        public const string Routing = "NServiceBus.SagaTimeouts.Routing";
        public const string InfrastructureMessage = "NServiceBus.InfrastructureMessage";
        public const string EnclosedMessageTypes = "NServiceBus.EnclosedMessageTypes";
        public const string ContentType = "NServiceBus.ContentType";
        public const string MessageId = "NServiceBus.MessageId";
        public const string TimeSent = "NServiceBus.TimeSent";
    }

    public static class WireNames
    {
        public const string TimeoutRequested = "NServiceBus.SagaTimeouts.TimeoutRequested";
        public const string TimeoutRescheduled = "NServiceBus.SagaTimeouts.TimeoutRescheduled";
        public const string TimeoutCanceled = "NServiceBus.SagaTimeouts.TimeoutCanceled";
        public const string TimeoutTriggered = "NServiceBus.SagaTimeouts.TimeoutTriggered";
        public const string TimeoutChangeRejected = "NServiceBus.SagaTimeouts.TimeoutChangeRejected";
        public const string SagaCompleted = "NServiceBus.SagaTimeouts.SagaCompleted";
        public const string EndpointStarted = "NServiceBus.SagaTimeouts.EndpointStarted";
        public const string RescheduleTimeout = "NServiceBus.SagaTimeouts.RescheduleTimeout";
        public const string CancelTimeout = "NServiceBus.SagaTimeouts.CancelTimeout";
    }

    public const string ControlContentType = "application/vnd.particular.control+json";

    /// <summary>The majors ServiceControl speaks, with the latest minor of each. ServiceControl speaks every minor up to it.</summary>
    public static ProtocolVersion Latest { get; } = new(1, 0);

    public static bool SupportsMajor(int major) => major == Latest.Major;

    public static string Format(ProtocolVersion version) => $"{Name}/{version}";

    public static bool TryParse(string? header, [NotNullWhen(true)] out string? name, out ProtocolVersion version)
    {
        name = null;
        version = default;

        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        var slash = header.IndexOf('/');
        if (slash <= 0 || slash == header.Length - 1)
        {
            return false;
        }

        var versionText = header[(slash + 1)..];
        if (!ProtocolVersion.TryParse(versionText, out version))
        {
            return false;
        }

        name = header[..slash];
        return true;
    }
}

/// <summary>A protocol version. Versions order by major, then minor.</summary>
public readonly record struct ProtocolVersion(int Major, int Minor) : IComparable<ProtocolVersion>
{
    public int CompareTo(ProtocolVersion other) => Major != other.Major ? Major.CompareTo(other.Major) : Minor.CompareTo(other.Minor);

    public static bool operator <(ProtocolVersion left, ProtocolVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(ProtocolVersion left, ProtocolVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(ProtocolVersion left, ProtocolVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(ProtocolVersion left, ProtocolVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"{Major}.{Minor}";

    public static bool TryParse(string? text, out ProtocolVersion version)
    {
        version = default;
        var parts = text?.Split('.');
        if (parts is not { Length: 2 }
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        version = new ProtocolVersion(major, minor);
        return true;
    }
}

/// <summary>
/// An action an endpoint can take. Each records the protocol version that introduced it, and ServiceControl
/// checks it against the lowest version of the endpoint's instances before it builds a command.
/// </summary>
public sealed record ProtocolFeature(string Name, ProtocolVersion IntroducedIn)
{
    public static ProtocolFeature Reschedule { get; } = new("reschedule", new(1, 0));
    public static ProtocolFeature Cancel { get; } = new("cancel", new(1, 0));
    public static ProtocolFeature RescheduleWithPayload { get; } = new("reschedule-with-payload", new(1, 0));

    public bool IsSupportedBy(ProtocolVersion endpoint) => endpoint.Major == IntroducedIn.Major && endpoint >= IntroducedIn;
}
