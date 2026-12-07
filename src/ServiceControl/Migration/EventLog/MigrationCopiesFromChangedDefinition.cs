namespace ServiceControl.Migration.EventLog;

using System;
using System.Globalization;
using ServiceControl.EventLog;

class MigrationCopiesFromChangedDefinition : EventLogMappingDefinition<MigrationCopiesFromChanged>
{
    public MigrationCopiesFromChangedDefinition()
    {
        Description(Describe);

        RaisedAt(m => m.ChangedAt);
    }

    static string Describe(MigrationCopiesFromChanged change)
    {
        var id = change.CategoryId;
        var later = change.CopiesFrom is { } next && (change.PreviousCopiesFrom is not { } previous || next > previous);

        var description = (later, change.CopiesFrom, change.PreviousCopiesFrom) switch
        {
            (true, { } date, { } previousDate) => $"The background data migration of {id} copies from {Format(date)} instead of {Format(previousDate)}. Rows already copied from before {Format(date)} stay in SQL.",
            (true, { } date, null) => $"The background data migration of {id} copies from {Format(date)} instead of every row RavenDB still holds. Rows already copied from before {Format(date)} stay in SQL.",
            (false, { } date, { } previousDate) => $"The background data migration of {id} copies from {Format(date)} instead of {Format(previousDate)}. The copy continues further back from where it reached.",
            (false, null, { } previousDate) => $"The background data migration of {id} copies every row RavenDB still holds instead of stopping at {Format(previousDate)}. The copy continues further back from where it reached.",
            _ => $"The background data migration of {id} copies every row RavenDB still holds."
        };

        if (change.Reopened)
        {
            description += $" {id} was Done and copies again.";
        }

        if (change.WaitsForRetry)
        {
            description += $" {id} is Failed, so the new date applies after it is retried.";
        }

        return description;
    }

    static string Format(DateTime value) => value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
