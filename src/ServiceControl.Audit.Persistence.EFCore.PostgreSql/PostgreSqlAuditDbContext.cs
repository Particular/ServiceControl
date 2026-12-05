namespace ServiceControl.Audit.Persistence.EFCore.PostgreSql;

using Microsoft.EntityFrameworkCore;
using Npgsql;
using ServiceControl.Audit.Persistence.EFCore.DbContexts;
using ServiceControl.Audit.Persistence.EFCore.Entities;

public class PostgreSqlAuditDbContext(DbContextOptions<PostgreSqlAuditDbContext> options) : AuditDbContext(options)
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

        optionsBuilder.UseSnakeCaseNamingConvention();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // The message lists hide system messages by default, so without IsSystemMessage here their counts read every row. The per-day audit count also reads ProcessedAt.
        modelBuilder.Entity<AuditMessageEntity>().HasIndex(e => e.TimeSent).IncludeProperties(e => e.IsSystemMessage);
        modelBuilder.Entity<AuditMessageEntity>().HasIndex(e => new { e.ReceivingEndpointName, e.TimeSent }).IncludeProperties(e => new { e.IsSystemMessage, e.ProcessedAt });
    }

    public override bool IsDuplicateKeyException(DbUpdateException exception)
    {
        var queue = new Queue<Exception>([exception]);
        while (queue.Count > 0)
        {
            var e = queue.Dequeue();
            if (e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return true;
            }

            if (e is AggregateException aggregateException)
            {
                foreach (var inner in aggregateException.InnerExceptions)
                {
                    queue.Enqueue(inner);
                }
            }

            if (e.InnerException != null)
            {
                queue.Enqueue(e.InnerException);
            }
        }

        return false;
    }

    protected override async Task<bool> TableExists(string table, CancellationToken cancellationToken = default) =>
        await Database
            .SqlQueryRaw<int>("""SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind = 'r' AND c.relname = {0} AND n.nspname = COALESCE(CAST({1} AS text), current_schema())) THEN 1 ELSE 0 END AS "Value" """, table, Schema ?? (object)DBNull.Value)
            .SingleAsync(cancellationToken) == 1;
}
