namespace ServiceControl.Migration.EventLog;

using ServiceControl.EventLog;

class MigrationCategoryRetriedDefinition : EventLogMappingDefinition<MigrationCategoryRetried>
{
    public MigrationCategoryRetriedDefinition()
    {
        Description(m => $"The background data migration of {m.CategoryId} was retried.");
        RaisedAt(m => m.RetriedAt);
    }
}
