namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

public class PostgreSqlTimeoutsDbContext(DbContextOptions<PostgreSqlTimeoutsDbContext> options) : TimeoutsDbContext(options)
{
    // The history table is partitioned by receive time, one partition a day, which the migration creates with SQL. A primary key of a
    // partitioned table has to contain the partition key, so a duplicate event is found by a lookup before the insert and not by the key.
    protected override void ConfigureHistory(EntityTypeBuilder<TimeoutHistoryEntity> history)
    {
        history.HasKey(h => new { h.ReceivedUtc, h.TimeoutId, h.Version, h.EventType, h.OperationKey });
        history.HasIndex(h => new { h.TimeoutId, h.Version });
    }
}
