namespace ServiceControl.Migration.EventLog;

using ServiceControl.EventLog;

class MigrationAcknowledgedDefinition : EventLogMappingDefinition<MigrationAcknowledged>
{
    public MigrationAcknowledgedDefinition()
    {
        Description(_ => "The finished data migration was acknowledged.");
        RaisedAt(m => m.AcknowledgedAt);
    }
}
