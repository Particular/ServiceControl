namespace ServiceControl.Migration.EventLog;

using ServiceControl.EventLog;

class MigrationCategoryResumedDefinition : EventLogMappingDefinition<MigrationCategoryResumed>
{
    public MigrationCategoryResumedDefinition()
    {
        Description(m => $"The background data migration of {m.CategoryId} was resumed.");
        RaisedAt(m => m.ResumedAt);
    }
}
