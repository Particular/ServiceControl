namespace ServiceControl.Persistence.DataMigration;

/// <summary>
/// The states an operator is shown, folded from the stored ones by <see cref="MigrationCheckpointRules.OperatorState(MigrationCategoryState)" />:
/// NotStarted for an optional category with no row, Copying for NotStarted, InProgress and Blocked, Paused for Paused,
/// Done for Complete, Failed for Halted and CompleteWithErrors, and Abandoned for Abandoned.
/// </summary>
public enum MigrationOperatorState
{
    NotStarted,
    Copying,
    Paused,
    Done,
    Failed,
    Abandoned
}
