namespace ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

public class SqlServerTimeoutsDbContext(DbContextOptions<SqlServerTimeoutsDbContext> options) : TimeoutsDbContext(options)
{
    /// <summary>Identifiers compare by their bytes, so a timeout ID that differs in case is another timeout, as it is on PostgreSQL.</summary>
    const string IdCollation = "Latin1_General_100_BIN2";

    protected override void IdColumn(PropertyBuilder property, int length)
    {
        base.IdColumn(property, length);
        property.UseCollation(IdCollation);
    }

    // The primary key is not the clustered key. Retention deletes from the head of the clustered key, which is the receive time, so the
    // oldest rows go first and ingestion at the tail does not meet the deletes. The key ignores a duplicate insert, which is how a
    // repeated event adds nothing.
    protected override void ConfigureHistory(EntityTypeBuilder<TimeoutHistoryEntity> history)
    {
        history.HasKey(h => new { h.TimeoutId, h.Version, h.EventType, h.OperationKey }).IsClustered(false);
        history.HasIndex(h => new { h.ReceivedUtc, h.TimeoutId }).IsClustered();
    }
}
