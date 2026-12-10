namespace ServiceControl.Api.Contracts;

/// <summary>
/// How a copies-from date change ended: <see cref="Changed"/> and <see cref="Unchanged"/> answer 200,
/// <see cref="InvalidCopiesFrom"/> 400, <see cref="NoSuchCategory"/> 404, <see cref="NotSupported"/> 501, and every
/// other value 409.
/// </summary>
public enum MigrationCopiesFromOutcome
{
    Changed,
    Unchanged,
    InvalidCopiesFrom,
    NoSuchCategory,
    CopyFinished,
    CopyCancelling,
    CategoryNotStarted,
    CategoryAbandoned,
    CategoryFailed,
    CopyStillStopping,
    CheckpointConflict,
    NotSupported
}
