namespace ServiceControl.Migration;

/// <summary>
/// How one run of the background copy ended, which tells the copier loop whether it is over or waits to be woken.
/// </summary>
enum OptionalCategoryCopyOutcome
{
    /// <summary>This persister keeps no checkpoints, or no migration has written a row. The loop ends.</summary>
    NothingToDo,
    /// <summary>
    /// Nothing is left that this run can copy, but an optional category is still to start, Paused, Failed, or started and
    /// not copyable by this build. The loop waits for an action from ServicePulse.
    /// </summary>
    Waiting,
    /// <summary>Every optional category is Done or Abandoned. The loop ends.</summary>
    Finished,
    /// <summary>An action from ServicePulse stopped the run so it could write a row. The loop waits for the wake that action sends.</summary>
    Interrupted,
    /// <summary>The cancel marker was carried out: every optional category that was not finished is Abandoned. The loop ends.</summary>
    Cancelled,
    /// <summary>The run ended on an error, which the coordinator reports. The loop waits to be woken.</summary>
    Stopped
}
