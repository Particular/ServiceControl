namespace ServiceControl.Persistence.EFCore.DataMigration;

using ServiceControl.EventLog;
using ServiceControl.Persistence.EFCore.Entities;

static class EventLogItemRowMapper
{
    public static EventLogItemEntity Map(EventLogItem item) => new()
    {
        // The values EventLogDataStore.Add stores for null, because both columns are NOT NULL.
        Description = item.Description ?? string.Empty,
        Severity = item.Severity,
        RaisedAt = item.RaisedAt,
        RelatedTo = item.RelatedTo ?? [],
        Category = item.Category,
        EventType = item.EventType
    };
}
