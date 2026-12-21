using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NServiceBus;
using TestingTool.Auditing;

namespace TestingTool.SagaTimeouts;

/// <summary>
/// Builds the wire messages of one timeout lifecycle of protocol <c>saga-timeouts/1.0</c>: requested at version 1, rescheduled at
/// version 2, then canceled at version 2 for an odd sequence and triggered at version 2 for an even one. "Triggered" means this
/// one timeout fired. The saga does not complete, so no saga completed event is sent.
/// </summary>
/// <remarks>
/// The endpoint is synthetic and reports <c>controlCommands: false</c>, so ServiceControl never sends it a command. Timeout and saga
/// ids take a per-run salt because the claim sequence restarts at 1 on every run, and ServiceControl ignores an event whose version
/// is not above the stored one.
/// </remarks>
public sealed class SagaTimeoutLoadMessageFactory(string shardId, TimeProvider time)
{
    public const string SagaType = "TestingTool.SagaTimeoutLoad.LoadSaga";
    public const string TimeoutType = "TestingTool.SagaTimeoutLoad.LoadTimeout";
    public const string ProtocolHeaderValue = "saga-timeouts/1.0";

    public const string TimeoutRequested = "NServiceBus.SagaTimeouts.TimeoutRequested";
    public const string TimeoutRescheduled = "NServiceBus.SagaTimeouts.TimeoutRescheduled";
    public const string TimeoutCanceled = "NServiceBus.SagaTimeouts.TimeoutCanceled";
    public const string TimeoutTriggered = "NServiceBus.SagaTimeouts.TimeoutTriggered";

    /// <summary>The wire messages of one lifecycle.</summary>
    public const int EventsPerLifecycle = 3;

    const string ProtocolHeader = "NServiceBus.SagaTimeouts.Protocol";
    const string JsonContentType = "application/json";

    static readonly TimeSpan RequestedDueIn = TimeSpan.FromMinutes(10);
    static readonly TimeSpan RescheduledDueIn = TimeSpan.FromMinutes(20);

    static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public SimulatedEndpoint Endpoint { get; } =
        SimulatedEndpoint.Create($"TestingTool.SagaTimeoutLoad-{shardId}", $"host-{shardId}-saga-timeout-load");

    public IReadOnlyList<RawAuditPayload> CreateLifecycle(long runSalt, long sequence)
    {
        var timeoutId = SimulatedEndpoint.DeterministicGuid($"{shardId}/{runSalt}/timeout/{sequence}").ToString("N");
        var sagaId = SimulatedEndpoint.DeterministicGuid($"{shardId}/{runSalt}/saga/{sequence}").ToString();
        var payload = new PayloadBody(JsonContentType, Encoding.UTF8.GetBytes($$"""{"sequence":{{sequence}}}"""));

        TimeoutEventBody Event(long version, string? timeoutMessageId = null, string? timeoutType = null, DateTimeOffset? dueUtc = null, string? correlationValue = null, PayloadBody? eventPayload = null) => new()
        {
            TimeoutType = timeoutType,
            DueUtc = dueUtc,
            TimeoutMessageId = timeoutMessageId,
            CorrelationValue = correlationValue,
            Payload = eventPayload,
            TimeoutId = timeoutId,
            Version = version,
            EndpointName = Endpoint.Name,
            HostId = Endpoint.HostId.ToString(),
            SagaType = SagaType,
            SagaId = sagaId,
            SentUtc = time.GetUtcNow(),
            ControlQueue = "",
            ControlCommands = false
        };

        string MessageId(string kind, long version) => SimulatedEndpoint.DeterministicGuid($"{timeoutId}/{kind}/{version}").ToString("N");

        var requested = Event(1, MessageId("request", 1), TimeoutType, time.GetUtcNow() + RequestedDueIn, $"load-{sequence}", payload);
        var rescheduled = Event(2, MessageId("reschedule", 2), TimeoutType, time.GetUtcNow() + RescheduledDueIn, eventPayload: payload);
        var (finalType, finalEvent) = sequence % 2 == 1
            ? (TimeoutCanceled, Event(2))
            : (TimeoutTriggered, Event(2));

        return
        [
            Build(TimeoutRequested, requested),
            Build(TimeoutRescheduled, rescheduled),
            Build(finalType, finalEvent)
        ];
    }

    static RawAuditPayload Build(string wireName, TimeoutEventBody body) => new(
        new Dictionary<string, string>
        {
            [Headers.EnclosedMessageTypes] = wireName,
            [ProtocolHeader] = ProtocolHeaderValue,
            [Headers.MessageId] = SimulatedEndpoint.DeterministicGuid($"{body.TimeoutId}/{wireName}/{body.Version}").ToString(),
            [Headers.ContentType] = JsonContentType,
            [Headers.TimeSent] = DateTimeOffsetHelper.ToWireFormattedString(body.SentUtc),
            ["TestingTool.Bypass"] = "true"
        },
        JsonSerializer.SerializeToUtf8Bytes(body, SerializerOptions));

    sealed record PayloadBody(string ContentType, byte[] Bytes);

    sealed record TimeoutEventBody
    {
        public string? TimeoutType { get; init; }
        public DateTimeOffset? DueUtc { get; init; }
        public string? TimeoutMessageId { get; init; }
        public string? CorrelationValue { get; init; }
        public PayloadBody? Payload { get; init; }
        public required string TimeoutId { get; init; }
        public required long Version { get; init; }
        public required string EndpointName { get; init; }
        public required string HostId { get; init; }
        public required string SagaType { get; init; }
        public required string SagaId { get; init; }
        public required DateTimeOffset SentUtc { get; init; }
        public required string ControlQueue { get; init; }
        public required bool ControlCommands { get; init; }
    }
}
