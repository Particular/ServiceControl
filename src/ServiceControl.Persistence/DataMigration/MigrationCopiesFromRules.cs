namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Globalization;

public static class MigrationCopiesFromRules
{
    /// <summary>
    /// The StartedAt and window a row stores so that its copies-from date is <paramref name="copiesFrom" />: StartedAt at
    /// whole seconds, and the whole seconds from <paramref name="copiesFrom" /> to it, or no window for no lower bound.
    /// </summary>
    /// <param name="startedAt">When the category started, or now for a row no run has stamped.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copiesFrom" /> is later than <paramref name="startedAt" />, which no window can express.</exception>
    public static (DateTime StartedAt, long? WindowSeconds) WindowFor(DateTime startedAt, DateTime? copiesFrom)
    {
        var start = ToWholeSecond(DateTime.SpecifyKind(startedAt, DateTimeKind.Utc));

        if (copiesFrom is not { } date)
        {
            return (start, null);
        }

        if (date > start)
        {
            throw new ArgumentOutOfRangeException(nameof(copiesFrom), copiesFrom, $"A copies-from date after the category started at {Format(start)} cannot be stored as a window.");
        }

        return (start, (start.Ticks - ToWholeSecond(date).Ticks) / TimeSpan.TicksPerSecond);
    }

    public static DateTime ToWholeSecond(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Kind);

    static string Format(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
