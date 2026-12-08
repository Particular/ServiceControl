namespace ServiceControl.Persistence.DataMigration;

/// <summary>
/// What an operator can do from ServicePulse. Cancel and Acknowledge act on the whole background copy, as
/// <see cref="MigrationCheckpointRules.AvailableActions" /> offers it; the others act on one optional category, as
/// <see cref="MigrationCheckpointRules.CategoryActions" /> offers them.
/// </summary>
public enum MigrationCopyAction
{
    Start,
    Pause,
    Resume,
    Retry,
    Abandon,
    Cancel,
    Acknowledge
}
