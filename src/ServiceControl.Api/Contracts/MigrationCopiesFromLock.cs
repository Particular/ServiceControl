namespace ServiceControl.Api.Contracts;

/// <summary>
/// Why a background category's copies-from date cannot change now. Each value is also the outcome a change would get.
/// </summary>
public enum MigrationCopiesFromLock
{
    CopyFinished,
    CopyCancelling,
    /// <summary>The category has not started. Its start takes the date.</summary>
    CategoryNotStarted,
    CategoryAbandoned,
    CategoryFailed
}
