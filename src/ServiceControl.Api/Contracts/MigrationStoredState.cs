namespace ServiceControl.Api.Contracts;

/// <summary>The state as the checkpoint row stores it, for operators who read the log beside the page.</summary>
public enum MigrationStoredState
{
    NotStarted,
    InProgress,
    Complete,
    CompleteWithErrors,
    Halted,
    Abandoned,
    Blocked,
    Paused
}
