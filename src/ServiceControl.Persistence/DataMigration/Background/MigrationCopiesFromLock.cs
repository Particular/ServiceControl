namespace ServiceControl.Persistence.DataMigration;

/// <summary>
/// Why a background category's copies-from date cannot change now, as <see cref="MigrationCopiesFromRules.Lock" /> judges it.
/// Phase locks come before row locks.
/// </summary>
public enum MigrationCopiesFromLock
{
    /// <summary>The whole background copy is Finished, so no date changes again.</summary>
    CopyFinished,

    /// <summary>A cancel is pending, and it abandons every outstanding category.</summary>
    CopyCancelling,

    /// <summary>The category has no row. Its start takes the date.</summary>
    CategoryNotStarted,

    /// <summary>The category is Abandoned, which is final.</summary>
    CategoryAbandoned,

    /// <summary>The category is Failed and cannot be retried, so a new date would never take effect.</summary>
    CategoryFailed
}
