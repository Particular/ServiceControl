namespace ServiceControl.TimeoutManagement.Persistence.EFCore;

using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using ServiceControl.TimeoutManagement.Persistence;

/// <summary>What differs between the relational providers: identifier quoting, the staging of a batch, the set-based ingest script, and bulk deletes.</summary>
public abstract class TimeoutsSqlDialect(string schema)
{
    public string Schema { get; } = schema;

    public abstract string Quote(string identifier);

    public string Table(string name) => $"{Quote(Schema)}.{Quote(name)}";

    /// <summary>Replaces the table tokens of a SQL template with the qualified table names.</summary>
    public string Expand(string template) => template
        .Replace("$SchemaName", Schema, StringComparison.Ordinal)
        .Replace("$Timeouts", Table("ActiveTimeouts"), StringComparison.Ordinal)
        .Replace("$History", Table("TimeoutHistory"), StringComparison.Ordinal)
        .Replace("$Operations", Table("Operations"), StringComparison.Ordinal)
        .Replace("$Tombstones", Table("SagaTombstones"), StringComparison.Ordinal)
        .Replace("$Instances", Table("EndpointInstances"), StringComparison.Ordinal)
        .Replace("$Parked", Table("Parked"), StringComparison.Ordinal)
        .Replace("$Leases", Table("Leases"), StringComparison.Ordinal)
        .Replace("$State", Table("ComponentState"), StringComparison.Ordinal);

    /// <summary>The statements that apply a staged batch, in order. Each runs in the ingest transaction.</summary>
    public abstract IReadOnlyList<IngestStep> IngestSteps { get; }

    /// <summary>Work that must happen outside the ingest transaction, such as creating the partitions the batch needs.</summary>
    public virtual Task PrepareIngest(DbConnection connection, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Copies the batch into the staging table the ingest script reads.</summary>
    public abstract Task Stage(DbConnection connection, DbTransaction transaction, IReadOnlyList<TimeoutEvent> events, CancellationToken cancellationToken = default);

    /// <summary>A statement that deletes at most {1} rows of a table that match a condition. The condition uses parameters from {0}.</summary>
    public abstract string DeleteBatch(string tableToken, string where);

    public abstract bool IsDuplicateKey(Exception exception);

    public abstract bool IsDeadlock(Exception exception);

    /// <summary>Deletes expired history and returns the number of rows removed. The default deletes from the head of the clustered key in small batches.</summary>
    public virtual async Task<int> DeleteExpiredHistory(TimeoutsDbContext db, DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default) =>
        await db.Database.ExecuteSqlRawAsync(Expand(DeleteBatch("$History", "\"ReceivedUtc\" < {0}")), [cutoffUtc, batchSize], cancellationToken).ConfigureAwait(false);

    /// <summary>Whether the staged column list of an event is valid for storage. Used by tests.</summary>
    public static string[] StagedColumns { get; } =
    [
        "Ord", "EventType", "TimeoutId", "Version", "Rnk", "EndpointName", "HostId", "SagaType", "SagaId", "SentUtc", "ReceivedUtc",
        "ControlQueue", "Routing", "OperationId", "OperationKey", "TimeoutType", "DueUtc", "MessageId", "CorrelationValue",
        "PayloadContentType", "Payload", "Reason", "RequestedChange", "ProtocolMajor", "ProtocolMinor"
    ];
}

public enum IngestStepKind
{
    Other,
    StateChange,
    History,
    Operation
}

/// <summary>One statement of the ingest script. A step with a condition runs only for batches that need it, which saves its round trip and its compile.</summary>
public sealed record IngestStep(string Name, IngestStepKind Kind, string Sql, Func<IReadOnlyList<TimeoutEvent>, bool>? AppliesTo = null);
