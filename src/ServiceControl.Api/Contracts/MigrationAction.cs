namespace ServiceControl.Api.Contracts;

/// <summary>
/// What an operator can do now. A category lists its own actions in <see cref="MigrationCategoryStatus.AvailableActions"/>,
/// and the whole background copy lists <see cref="Cancel"/> while it has work left and <see cref="Acknowledge"/> once it is finished,
/// in <see cref="MigrationStatus.AvailableActions"/>.
/// </summary>
public enum MigrationAction
{
    Start,
    Pause,
    Resume,
    Retry,
    Abandon,
    Cancel,
    Acknowledge
}
