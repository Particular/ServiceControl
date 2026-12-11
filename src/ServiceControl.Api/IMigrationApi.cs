#nullable enable
namespace ServiceControl.Api;

using System;
using System.Threading;
using System.Threading.Tasks;
using Contracts;

/// <summary>
/// The data migration's status and the control of its background copy. The implementation resolves the persister's
/// checkpoint store optionally: without one, which is every RavenDB instance, the status reports
/// <see cref="MigrationPhase.None"/> and every action reports that it is not supported. An action that writes a
/// checkpoint row stops the running copy first and wakes the copier afterwards, so the next run reads what it wrote. The
/// status in every response includes error text, because every action needs the manage permission.
/// </summary>
public interface IMigrationApi
{
    /// <summary>
    /// A point-in-time snapshot of the migration. <paramref name="includeErrors"/> says whether the caller may read
    /// error text; without it the response says only that an error exists.
    /// </summary>
    Task<MigrationStatus> GetStatus(bool includeErrors, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts an optional category that has no row. A category with a copy range copies back to <paramref name="copiesFrom"/>,
    /// or to the earliest date it accepts when that is null; any other category copies every row and refuses a date.
    /// </summary>
    Task<MigrationActionResponse> Start(string categoryId, DateTime? copiesFrom, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops copying the category and keeps it stopped, across restarts, until it is resumed. The other categories carry on.
    /// </summary>
    Task<MigrationActionResponse> Pause(string categoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies a Paused category again from its last committed batch. Also wakes a copier that stopped on an error in a
    /// category still copying, so the category is tried again without a restart.
    /// </summary>
    Task<MigrationActionResponse> Resume(string categoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies a Failed category again from the start. The event log cannot be retried, because its rows cannot be told
    /// from live ones once ServiceControl has opened on SQL.
    /// </summary>
    Task<MigrationActionResponse> Retry(string categoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives up the rest of an optional category, and of every category that needs its data. What it copied stays.
    /// </summary>
    Task<MigrationActionResponse> Abandon(string categoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the copier to abandon every optional category left, started or not. The abandon itself runs in the copier once
    /// its engine has stopped, so the response reports the cancelling phase, not the finished one.
    /// </summary>
    Task<MigrationActionResponse> Cancel(CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the operator has seen the finished background copy, after which the status reports phase none. Accepted
    /// only while the phase is finished. The checkpoint rows stay.
    /// </summary>
    Task<MigrationActionResponse> Acknowledge(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets how far back a started category with a copy range copies. Nothing already copied is read again: a later date
    /// stops the walk sooner and keeps what it copied, and an earlier date continues from where the walk got to, which
    /// reopens a Done category.
    /// </summary>
    /// <param name="categoryId">The category to change.</param>
    /// <param name="copiesFrom">The oldest instant to copy, in UTC, or null for no lower bound.</param>
    /// <param name="cancellationToken">Ends the wait for the gate and for the running copy to stop. The save itself is not cancelled once it is sent.</param>
    Task<MigrationCopiesFromResponse> ChangeCopiesFrom(string categoryId, DateTime? copiesFrom, CancellationToken cancellationToken = default);
}
