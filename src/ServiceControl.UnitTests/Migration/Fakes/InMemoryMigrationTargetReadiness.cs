#nullable enable
namespace ServiceControl.UnitTests.Migration.Fakes;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Persistence.DataMigration;

// Refuses a cancelled token as the EF Core store does, so a marker read on a run token the stop has already cancelled fails here too.
public sealed class InMemoryMigrationTargetReadiness(TimeProvider timeProvider) : IMigrationTargetReadiness
{
    public DateTime? HostOpenedMarker { get; set; }

    public DateTime? CancelRequestedMarker { get; set; }

    public DateTime? AcknowledgedMarker { get; set; }

    public IReadOnlyList<IMigrationStartupCheck> ContributedChecks() => [];

    public IReadOnlyList<MigrationSettingValue> Configuration => [];

    public Task RecordHostOpened(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HostOpenedMarker ??= Now;
        return Task.CompletedTask;
    }

    public async Task<bool> HasHostOpened(CancellationToken cancellationToken = default) => await HostOpenedAt(cancellationToken) is not null;

    public Task<DateTime?> HostOpenedAt(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(HostOpenedMarker);
    }

    public Task<DateTime?> CancelRequestedAt(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CancelRequestedMarker);
    }

    public Task RecordCancelRequested(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancelRequestedMarker ??= Now;
        return Task.CompletedTask;
    }

    public Task ClearCancelRequested(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancelRequestedMarker = null;
        return Task.CompletedTask;
    }

    public Task<DateTime?> AcknowledgedAt(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(AcknowledgedMarker);
    }

    public Task RecordAcknowledged(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AcknowledgedMarker ??= Now;
        return Task.CompletedTask;
    }

    DateTime Now => timeProvider.GetUtcNow().UtcDateTime;
}
