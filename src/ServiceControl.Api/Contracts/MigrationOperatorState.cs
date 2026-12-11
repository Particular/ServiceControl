namespace ServiceControl.Api.Contracts;

/// <summary>
/// The states an operator is shown. <see cref="NotStarted"/> is an optional category nobody has started or abandoned yet,
/// which has no checkpoint row. Of the stored states, NotStarted, InProgress and Blocked are outstanding: the optional category
/// the copier is on is <see cref="Copying"/> and every other outstanding optional category is <see cref="Waiting"/>. Paused is
/// <see cref="Paused"/>, Complete is <see cref="Done"/>, Halted and CompleteWithErrors are <see cref="Failed"/>, and Abandoned
/// is <see cref="Abandoned"/>.
/// </summary>
public enum MigrationOperatorState
{
    NotStarted,
    Copying,
    Waiting,
    Paused,
    Done,
    Failed,
    Abandoned
}
