namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Globalization;

/// <summary>
/// The rules for a windowed category's copies-from date that the status API, the start and the date change share:
/// whether the date can change now, what bounds the copy, which requested dates are accepted, and the window a row
/// stores for a date. Pure functions with no I/O. Every date they compare, store or return is at whole seconds, so both
/// SQL providers read back exactly what was written.
/// </summary>
public static class MigrationCopiesFromRules
{
    public const string NotUtcReason = "The date must be a UTC time, such as 2026-10-01T00:00:00Z.";

    /// <summary>
    /// Why the category's date cannot change in this phase, or null when it can. A finished or cancelling copy locks every
    /// category, and so does an acknowledged one, which reports None while its rows remain; otherwise a category with no
    /// row is locked, because its start takes the date, an Abandoned row is locked, and so is a Failed row whose category
    /// cannot be retried.
    /// </summary>
    /// <param name="phase">The phase from <see cref="MigrationCheckpointRules.Phase" />.</param>
    /// <param name="checkpoint">The category's row, or null when it has none.</param>
    public static MigrationCopiesFromLock? Lock(MigrationCopyPhase phase, MigrationCheckpoint? checkpoint)
    {
        if (phase == MigrationCopyPhase.Finished || (phase == MigrationCopyPhase.None && checkpoint is not null))
        {
            return MigrationCopiesFromLock.CopyFinished;
        }

        if (phase == MigrationCopyPhase.Cancelling)
        {
            return MigrationCopiesFromLock.CopyCancelling;
        }

        if (checkpoint is null)
        {
            return MigrationCopiesFromLock.CategoryNotStarted;
        }

        if (checkpoint.State == MigrationCategoryState.Abandoned)
        {
            return MigrationCopiesFromLock.CategoryAbandoned;
        }

        if (checkpoint.State.IsFailed() && !MigrationCheckpointRules.CanBeRetriedOnceOpen(checkpoint.CategoryId))
        {
            return MigrationCopiesFromLock.CategoryFailed;
        }

        return null;
    }

    public static MigrationLowerBound LowerBound(MigrationCheckpoint checkpoint) =>
        MigrationCheckpointRules.CopiesFromOf(checkpoint) is null ? MigrationLowerBound.None : MigrationLowerBound.Date;

    /// <summary>
    /// How long SQL keeps a windowed category's rows, which bounds its copies-from date from below, or null for a
    /// category SQL keeps for ever.
    /// </summary>
    public static TimeSpan? RetentionFor(string categoryId, TimeSpan eventRetentionPeriod, TimeSpan errorRetentionPeriod) => categoryId switch
    {
        MigrationCategoryIds.EventLog => eventRetentionPeriod,
        MigrationCategoryIds.ArchivedAndResolvedFailedMessages => errorRetentionPeriod,
        _ => null
    };

    /// <summary>
    /// The StartedAt and window a row stores so that its copies-from date is <paramref name="copiesFrom" />: StartedAt at
    /// whole seconds, and the whole seconds from <paramref name="copiesFrom" /> to it, or no window for no lower bound.
    /// </summary>
    /// <param name="startedAt">When the category started, or now for a row no run has stamped.</param>
    /// <param name="copiesFrom">The date after <see cref="Normalize" />, never later than <paramref name="startedAt" />.</param>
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

    /// <summary>
    /// The latest date a change accepts: when a host first opened on SQL, at whole seconds, because RavenDB takes no
    /// writes after that. Null before any host opened.
    /// </summary>
    public static DateTime? Latest(DateTime? hostOpenedAt) => ToWholeSecond(hostOpenedAt);

    /// <summary>
    /// The earliest date a change accepts: the start of the UTC day holding <paramref name="now" /> less the retention
    /// period, but never later than <paramref name="latest" />. Null for a category SQL keeps for ever.
    /// </summary>
    public static DateTime? Earliest(TimeSpan? retention, DateTime now, DateTime? latest)
    {
        if (retention is not { } period)
        {
            return null;
        }

        var nowTicks = DateTime.SpecifyKind(now, DateTimeKind.Utc).Ticks;
        var past = new DateTime(period.Ticks >= nowTicks ? 0 : nowTicks - period.Ticks, DateTimeKind.Utc);
        var earliest = past.Date;

        return latest is { } bound && bound < earliest ? bound : earliest;
    }

    /// <summary>
    /// The requested date as a change compares, validates and stores it: in UTC, at whole seconds. A value bound from
    /// text with an offset arrives as local time and is converted.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="requested" /> has no kind, which a change refuses with <see cref="NotUtcReason" /> instead.</exception>
    public static DateTime? Normalize(DateTime? requested) => requested switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } => throw new ArgumentException($"{requested.Value:O} has no time zone, so it cannot be compared with a stored date.", nameof(requested)),
        { Kind: DateTimeKind.Local } local => ToWholeSecond(local.ToUniversalTime()),
        { } utc => ToWholeSecond(utc)
    };

    /// <summary>
    /// Whether the request asks for the lower bound the row already has: the same date at whole seconds, or null on a row
    /// with no lower bound.
    /// </summary>
    public static bool IsUnchanged(MigrationCheckpoint checkpoint, DateTime? requested) =>
        requested is null
            ? LowerBound(checkpoint) == MigrationLowerBound.None
            : MigrationCheckpointRules.CopiesFromOf(checkpoint) is { } stored && ToWholeSecond(stored) == ToWholeSecond(requested.Value);

    /// <summary>
    /// Why a requested date is out of range, or null when it is in range. The checks run in this order: no date for a
    /// category with a retention period, later than <see cref="Latest" />, in the future before any host opened, earlier
    /// than <see cref="Earliest" />.
    /// </summary>
    /// <param name="categoryId">The category the date is for, named in the reason.</param>
    /// <param name="requested">The date after <see cref="Normalize" />.</param>
    /// <param name="retention">The category's retention period, from <see cref="RetentionFor" />.</param>
    /// <param name="hostOpenedAt">When a host first opened on SQL, or null.</param>
    /// <param name="now">The current time in UTC.</param>
    public static string? Refusal(string categoryId, DateTime? requested, TimeSpan? retention, DateTime? hostOpenedAt, DateTime now)
    {
        var latest = Latest(hostOpenedAt);
        var earliest = Earliest(retention, now, latest);

        if (requested is not { } date)
        {
            return earliest is { } bound
                ? $"{categoryId} needs a date, because SQL keeps its rows only for its retention period. Choose {Format(bound)} or later."
                : null;
        }

        if (latest is { } last && date > last)
        {
            return $"{categoryId} can copy from {Format(last)} at the latest, when ServiceControl first opened on SQL. RavenDB holds no newer rows.";
        }

        if (latest is null && date > now)
        {
            return "The date must not be in the future.";
        }

        if (earliest is { } first && date < first)
        {
            return $"{categoryId} can copy from {Format(first)} at the earliest. Older rows are past its retention period, so SQL deletes them soon after they are copied.";
        }

        return null;
    }

    public static DateTime ToWholeSecond(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Kind);

    public static DateTime? ToWholeSecond(DateTime? value) => value is { } date ? ToWholeSecond(date) : null;

    static string Format(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
