namespace ServiceControl.Api.Contracts;

/// <summary>
/// The copier's run state. <see cref="Stopped"/> means this start's run ended on an error and does not run again
/// before a resume or a restart.
/// </summary>
public enum MigrationCopierRunState
{
    Idle,
    Running,
    Stopping,
    Stopped
}
