namespace ServiceControl.Audit.Persistence.EFCore.Implementation;

using Microsoft.Extensions.DependencyInjection;
using NServiceBus.CustomChecks;
using ServiceControl.Audit.Persistence.EFCore.Abstractions;
using ServiceControl.Audit.Persistence.EFCore.DbContexts;
using ServiceControl.Audit.Persistence.EFCore.Infrastructure;
using ServiceControl.Audit.Persistence.EFCore.Infrastructure.Metrics;

class AuditRetentionCustomCheck(
    IServiceScopeFactory scopeFactory,
    IAuditPartitionManager partitions,
    EFPersisterSettings settings,
    TimeProvider timeProvider,
    AuditRetentionCustomCheck.State state)
    : CustomCheck("Audit retention", "ServiceControl.Audit Health", TimeSpan.FromHours(1))
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromHours(3);

    public override async Task<CheckResult> PerformCheck(CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

        var overdueBefore = AuditHours.Truncate(timeProvider.GetUtcNow().UtcDateTime - settings.AuditRetentionPeriod - Tolerance);

        List<string> overdue = [];
        foreach (var entity in Entities)
        {
            if (await partitions.OldestExpired(dbContext, entity, overdueBefore, cancellationToken) is { } oldest)
            {
                overdue.Add($"{entity} from {oldest:u}");
            }
        }

        if (overdue.Count == 0)
        {
            return CheckResult.Pass;
        }

        var cause = state.LastFailure is { } lastFailure
            ? $"Last sweep failure: {lastFailure}."
            : "No sweep failed since this instance started, so the sweep removes rows slower than they expire or did not complete yet.";

        return CheckResult.Failed(
            $"Audit retention is behind. Rows stay more than {Tolerance.TotalHours:0} hours after the retention period of {settings.AuditRetentionPeriod} ended for them: {string.Join(", ", overdue)}. " +
            $"The database grows while this continues. {cause} See https://docs.particular.net/servicecontrol/troubleshooting for guidance on resolving the issue.");
    }

    static readonly AuditRetentionEntity[] Entities = Enum.GetValues<AuditRetentionEntity>();

    internal class State
    {
        volatile string? lastFailure;

        public string? LastFailure => lastFailure;

        public void SweepSucceeded() => lastFailure = null;

        public void SweepFailed(string reason) => lastFailure = reason;
    }
}
