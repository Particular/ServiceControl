namespace ServiceControl.Migration.EventLog;

using System.Linq;
using ServiceControl.EventLog;

class MigrationCategoryAbandonedDefinition : EventLogMappingDefinition<MigrationCategoryAbandoned>
{
    public MigrationCategoryAbandonedDefinition()
    {
        Severity(global::ServiceControl.EventLog.Severity.Warning);
        Description(Describe);
        RaisedAt(m => m.AbandonedAt);
    }

    static string Describe(MigrationCategoryAbandoned abandoned)
    {
        var description = $"The background data migration of {abandoned.CategoryId} was abandoned after copying {abandoned.CopiedCount} rows. What it copied stays in SQL.";
        var dependants = abandoned.AbandonedCategoryIds.Where(id => id != abandoned.CategoryId).ToArray();

        return dependants.Length == 0
            ? description
            : $"{description} {string.Join(", ", dependants)} {(dependants.Length == 1 ? "was" : "were")} abandoned too, because {(dependants.Length == 1 ? "it needs" : "they need")} its data.";
    }
}
