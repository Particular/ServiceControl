namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The target's own startup checks, plus the markers kept in the target database: that a host has already started
/// on it, that an operator asked to cancel the background copy, and that an operator acknowledged the finished copy. The markers belong to the database rather than
/// to the instance, so they survive a restart and a crash.
/// </summary>
public interface IMigrationTargetReadiness
{
    /// <summary>
    /// The checks this target wants run before the copy starts, in the order they must run.
    /// </summary>
    IReadOnlyList<IMigrationStartupCheck> ContributedChecks();

    /// <summary>
    /// The settings the target uses, each with where it came from, with secrets masked. Answers without opening the target.
    /// </summary>
    IReadOnlyList<MigrationSettingValue> Configuration { get; }

    /// <summary>
    /// Stamps the marker the first time a host opens on the target, and leaves that first stamp alone on every start after it.
    /// </summary>
    Task RecordHostOpened(CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a host has already opened on the target, which is what makes discarding a partial copy a loss rather than a clean abort.
    /// </summary>
    Task<bool> HasHostOpened(CancellationToken cancellationToken = default);

    /// <summary>
    /// When a host first opened on the target, or null when none has.
    /// </summary>
    Task<DateTime?> HostOpenedAt(CancellationToken cancellationToken = default);

    /// <summary>
    /// When a cancel of the background copy was requested, or null when none is pending. The copier clears it once
    /// every outstanding optional category is abandoned, or when it finds none outstanding.
    /// </summary>
    Task<DateTime?> CancelRequestedAt(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stamps the cancel marker, and leaves the first stamp alone when it is already set.
    /// </summary>
    Task RecordCancelRequested(CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the cancel marker. Does nothing when it is not set.
    /// </summary>
    Task ClearCancelRequested(CancellationToken cancellationToken = default);

    /// <summary>
    /// When an operator acknowledged the finished background copy, or null when none has. The checkpoint rows stay.
    /// </summary>
    Task<DateTime?> AcknowledgedAt(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stamps the acknowledged marker, and leaves the first stamp alone when it is already set.
    /// </summary>
    Task RecordAcknowledged(CancellationToken cancellationToken = default);
}
