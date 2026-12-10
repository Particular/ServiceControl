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
            (true, { } date, { } previousDate) => $"The background data migration of {id} copies from {Format(date)} instead of {Format(previousDate)}. Any rows already copied from before {Format(date)} are not removed.",
            (true, { } date, null) => $"The background data migration of {id} copies from {Format(date)} instead of all rows. Any rows already copied from before {Format(date)} are not removed.",
            (false, { } date, { } previousDate) => $"The background data migration of {id} copies from {Format(date)} instead of {Format(previousDate)}.",
            (false, null, { } previousDate) => $"The background data migration of {id} copies every row instead of stopping at {Format(previousDate)}.",
            _ => $"The background data migration of {id} copies every row."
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
