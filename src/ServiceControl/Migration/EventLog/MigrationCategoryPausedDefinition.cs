namespace ServiceControl.Migration.EventLog;

using ServiceControl.EventLog;

class MigrationCategoryPausedDefinition : EventLogMappingDefinition<MigrationCategoryPaused>
{
    public MigrationCategoryPausedDefinition()
    {
        Description(m => $"The background data migration of {m.CategoryId} was paused. RavenDB keeps deleting data older than its retention while the copy is paused.");
        RaisedAt(m => m.PausedAt);
    }
}
