namespace ServiceControl.Api.Contracts;

/// <summary>
/// Where the background copy stands as a whole. The host opens only once every required category is finished, so
/// by the time anything reads this the required copy is history and only the optional categories can be live. When
/// several phases apply, the one that needs the operator most wins: <see cref="Copying"/>, then <see cref="Failed"/>,
/// then <see cref="Paused"/>, then <see cref="Waiting"/>, then <see cref="NotStarted"/>.
/// </summary>
public enum MigrationPhase
{
    /// <summary>No checkpoint row exists, so no migration has touched this database.</summary>
    None,
    /// <summary>Every optional category left is waiting to be started or abandoned.</summary>
    NotStarted,
    /// <summary>A started optional category is outstanding and this build cannot copy it, so nothing runs.</summary>
    Waiting,
    /// <summary>A started optional category can be copied, so the background copy runs or is about to.</summary>
    Copying,
    /// <summary>An optional category is paused and nothing else is copying.</summary>
    Paused,
    /// <summary>A cancel was requested and the copier abandons every optional category left once its engine has stopped.</summary>
    Cancelling,
    /// <summary>An optional category is Failed and nothing else is copying.</summary>
    Failed,
    /// <summary>Every optional category is Done or Abandoned.</summary>
    Finished
}
