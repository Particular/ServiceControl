namespace ServiceControl.Api.Contracts;

/// <summary>
/// How an action ended: <see cref="Accepted"/> answers 202, <see cref="InvalidCopiesFrom"/> 400,
/// <see cref="NoSuchCategory"/> 404, <see cref="NotSupported"/> 501, and every other value 409.
/// </summary>
public enum MigrationActionOutcome
{
    Accepted,
    /// <summary>The action is not in the available actions of the category or of the copy as they stand now.</summary>
    NotAvailable,
    /// <summary>This build does not know the category id.</summary>
    NoSuchCategory,
    /// <summary>A start was given a date the category does not accept.</summary>
    InvalidCopiesFrom,
    /// <summary>The running copy did not stop in time, so nothing was written.</summary>
    CopyStillStopping,
    /// <summary>Another writer saved the category's checkpoint first, so nothing was written.</summary>
    CheckpointConflict,
    NotSupported
}
