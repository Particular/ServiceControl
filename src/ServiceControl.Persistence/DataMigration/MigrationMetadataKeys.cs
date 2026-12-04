namespace ServiceControl.Persistence.DataMigration;

/// <summary>
/// Keys for the extra values a source attaches to a <see cref="MigrationRow" />. The source works each value out
/// itself, so the target never needs to know how the source stores it.
/// </summary>
public static class MigrationMetadataKeys
{
    /// <summary>
    /// The instant a failed message moved to its current status, as a UTC <see cref="System.DateTime" />. The retention sweep
    /// ages a row out from this instant.
    /// </summary>
    public const string StatusChangedAt = "StatusChangedAt";

    /// <summary>
    /// The time the source last changed the row's document, as a UTC <see cref="System.DateTime" />.
    /// </summary>
    public const string LastModified = "LastModified";

    /// <summary>
    /// The instant the source's own retention removes the row, as a UTC <see cref="System.DateTime" />. Only a row of a category
    /// that skips what retention removes carries it. The engine skips a row whose instant has passed as
    /// <see cref="MigrationSkipReason.PastRetention" />, before it reads the row's body.
    /// </summary>
    public const string ExpiresAt = "ExpiresAt";

    /// <summary>
    /// A <see cref="bool" /> that is true on an archived or resolved message the source holds no status change time for, so its
    /// <see cref="StatusChangedAt" /> is its newest attempt instead. Other rows carry no value.
    /// </summary>
    public const string StatusChangedAtFromLastAttempt = "StatusChangedAtFromLastAttempt";

    /// <summary>
    /// A <see cref="bool" /> that is true on a resolved message the source holds an edit lock for. The copy does not bring the lock across.
    /// Other rows carry no value.
    /// </summary>
    public const string EditLockNotCopied = "EditLockNotCopied";

    /// <summary>
    /// The time the source last stored a failed error import, as a UTC <see cref="System.DateTime" />.
    /// RavenDB keeps no failure time, so the target stores this one as the failure time, and replay runs the oldest first by it.
    /// </summary>
    public const string FailedAt = "FailedAt";

    /// <summary>
    /// A <see cref="bool" /> that is true when the row is a result of a check the source's own storage runs about itself.
    /// Rows that are not such a result carry no value.
    /// </summary>
    public const string SourceStorageCheck = "SourceStorageCheck";

    /// <summary>
    /// A <see cref="bool" /> on every retry-issued failed message. It is true when the source still holds a retry claim
    /// for the message, and false when the source had already released it. Other rows carry no value.
    /// </summary>
    public const string RetryClaimHeld = "RetryClaimHeld";
}
