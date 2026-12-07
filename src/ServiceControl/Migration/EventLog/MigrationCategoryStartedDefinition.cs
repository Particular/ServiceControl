namespace ServiceControl.Migration.EventLog;

using System;
using System.Globalization;
using ServiceControl.EventLog;

class MigrationCategoryStartedDefinition : EventLogMappingDefinition<MigrationCategoryStarted>
{
    public MigrationCategoryStartedDefinition()
    {
        Description(m => m.CopiesFrom is { } date
            ? $"The background data migration of {m.CategoryId} started. It copies from {date.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)}."
            : $"The background data migration of {m.CategoryId} started. It copies every row RavenDB still holds.");
        RaisedAt(m => m.StartedAt);
    }
}
