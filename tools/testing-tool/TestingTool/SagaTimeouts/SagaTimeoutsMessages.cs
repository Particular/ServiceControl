using System.Text.Json.Serialization;
using NServiceBus;

namespace TestingTool.SagaTimeouts;

/// <summary>Which lifetime a saga instance gets, and whether the scenario ever touches its timeout.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ManagedTimeoutRole
{
    /// <summary>The timeout lives about 90 seconds, and the scenario may reschedule or cancel it once.</summary>
    Quick,

    /// <summary>The timeout lives 5 minutes and the scenario never touches it, so an operator can act on it.</summary>
    Manual
}

/// <summary>Starts one saga instance, which schedules its one timeout. <see cref="InstanceKey"/> correlates the later messages.</summary>
public sealed class StartManagedTimeoutSaga : ICommand
{
    public string InstanceKey { get; set; } = "";
    public string RunId { get; set; } = "";
    public long Sequence { get; set; }
    public ManagedTimeoutRole Role { get; set; }
    public TimeSpan Lifetime { get; set; }
}

/// <summary>Tells the saga to move its timeout to <see cref="Delay"/> after the saga handles this message.</summary>
public sealed class RescheduleManagedTimeout : ICommand
{
    public string InstanceKey { get; set; } = "";
    public TimeSpan Delay { get; set; }
}

/// <summary>Tells the saga to cancel its timeout.</summary>
public sealed class CancelManagedTimeout : ICommand
{
    public string InstanceKey { get; set; } = "";
}

/// <summary>
/// The timeout payload of a <see cref="ManagedTimeoutRole.Manual"/> saga. The role is also in the type name, so
/// ServicePulse groups and lists Manual timeouts apart from Quick ones.
/// </summary>
public sealed class ManualTimeout
{
    public string RunId { get; set; } = "";
    public long Sequence { get; set; }
    public ManagedTimeoutRole Role { get; set; } = ManagedTimeoutRole.Manual;
}

/// <summary>The timeout payload of a <see cref="ManagedTimeoutRole.Quick"/> saga.</summary>
public sealed class QuickTimeout
{
    public string RunId { get; set; } = "";
    public long Sequence { get; set; }
    public ManagedTimeoutRole Role { get; set; } = ManagedTimeoutRole.Quick;
}
