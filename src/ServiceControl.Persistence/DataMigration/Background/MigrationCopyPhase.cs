namespace ServiceControl.Persistence.DataMigration;

/// <summary>
/// Where the background copy of the optional categories stands as a whole, judged by
/// <see cref="MigrationCheckpointRules.Phase" /> from the checkpoint rows and the cancel marker alone. The host opens
/// only once every required category is finished, so the required copy is history by the time anything reads this.
/// </summary>
public enum MigrationCopyPhase
{
    /// <summary>No checkpoint row exists, so no migration has touched this database.</summary>
    None,
    /// <summary>No optional category is outstanding, and at least one is waiting for ServicePulse to start it.</summary>
    NotStarted,
    /// <summary>An outstanding optional category is started but this build cannot copy it, so nothing runs.</summary>
    Waiting,
    /// <summary>An outstanding optional category is copying, or about to.</summary>
    Copying,
    /// <summary>No optional category is copying, none is Failed, and at least one is Paused.</summary>
    Paused,
    /// <summary>The cancel marker is set: the copier abandons every optional category that is not finished once its engine has stopped.</summary>
    Cancelling,
    /// <summary>No optional category is copying, and at least one is Failed and waits for the operator.</summary>
    Failed,
    /// <summary>Every optional category is Done or Abandoned.</summary>
    Finished
}
