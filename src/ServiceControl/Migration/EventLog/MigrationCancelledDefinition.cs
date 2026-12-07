namespace ServiceControl.Migration.EventLog;

using ServiceControl.EventLog;

class MigrationCancelledDefinition : EventLogMappingDefinition<MigrationCancelled>
{
    public MigrationCancelledDefinition()
    {
        Severity(global::ServiceControl.EventLog.Severity.Warning);

        Description(m => $"The data migration was cancelled: {string.Join(", ", m.AbandonedCategoryIds)} abandoned after copying {m.CopiedCount} rows. ServiceControl stays on SQL; the activity feed does not show events from before the migration.");

        RaisedAt(m => m.CancelledAt);
    }
}
