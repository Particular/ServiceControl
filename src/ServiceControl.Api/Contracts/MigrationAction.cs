namespace ServiceControl.Api.Contracts;

/// <summary>
/// What an operator can do now. A category lists its own actions in <see cref="MigrationCategoryStatus.AvailableActions"/>,
/// and the whole background copy lists <see cref="Cancel"/> in <see cref="MigrationStatus.AvailableActions"/>.
/// </summary>
public enum MigrationAction
{
    Start,
    Pause,
    Resume,
    Retry,
    Abandon,
    Cancel
}
