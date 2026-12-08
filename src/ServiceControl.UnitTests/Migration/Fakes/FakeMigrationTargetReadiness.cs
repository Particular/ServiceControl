namespace ServiceControl.UnitTests.Migration.Fakes;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Persistence.DataMigration;

public sealed class FakeMigrationTargetReadiness : IMigrationTargetReadiness
{
    /// <summary>
    /// How many times the run asked for the target's checks.
    /// </summary>
    public int ChecksRequested { get; private set; }

    bool hostOpened;

    public IReadOnlyList<MigrationSettingValue> Configuration { get; set; } = [];

    public IReadOnlyList<IMigrationStartupCheck> ContributedChecks()
    {
        ChecksRequested++;
        return [];
    }

    public Task RecordHostOpened(CancellationToken cancellationToken = default)
    {
        hostOpened = true;
        return Task.CompletedTask;
    }

    public Task<bool> HasHostOpened(CancellationToken cancellationToken = default) => Task.FromResult(hostOpened);

    public Task<DateTime?> HostOpenedAt(CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(hostOpened ? DateTime.UnixEpoch : null);

    public Task<DateTime?> CancelRequestedAt(CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(null);

    public Task RecordCancelRequested(CancellationToken cancellationToken = default) => throw new NotSupportedException("The guided run never cancels the background copy.");

    public Task ClearCancelRequested(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<DateTime?> AcknowledgedAt(CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(null);

    public Task RecordAcknowledged(CancellationToken cancellationToken = default) => throw new NotSupportedException("The guided run never acknowledges the background copy.");
}
