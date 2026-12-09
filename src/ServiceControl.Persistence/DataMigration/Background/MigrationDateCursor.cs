namespace ServiceControl.Persistence.DataMigration;

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

/// <summary>
/// Where a newest-first walk got to: the walk date of the last row it passed, and that row's source id. It is saved as
/// text in the checkpoint's cursor: <see cref="At" /> in UTC in the round-trip ("O") format, one space, then the source
/// id, which may itself contain spaces, such as "2026-11-03T10:15:00.1234567Z EventLogItems/1234".
/// </summary>
/// <param name="At">The walk date of the last row passed, in UTC.</param>
/// <param name="SourceId">That row's source id.</param>
/// <exception cref="ArgumentException"><paramref name="At" /> is not UTC, or <paramref name="SourceId" /> is empty.</exception>
public readonly record struct MigrationDateCursor(DateTime At, string SourceId)
{
    public DateTime At { get; } = At.Kind == DateTimeKind.Utc
        ? At
        : throw new ArgumentException($"A date cursor holds a UTC instant, and {At:O} is {At.Kind}.", nameof(At));

    public string SourceId { get; } = string.IsNullOrEmpty(SourceId)
        ? throw new ArgumentException("A date cursor names the source id of the row it passed.", nameof(SourceId))
        : SourceId;

    public override string ToString() => $"{At.ToString("O", CultureInfo.InvariantCulture)} {SourceId}";

    /// <exception cref="FormatException"><paramref name="cursor" /> is not a date cursor, such as a document id cursor or one whose instant is not UTC.</exception>
    public static MigrationDateCursor Parse(string cursor) =>
        TryParse(cursor, out var position)
            ? position
            : throw new FormatException($"'{cursor}' is not a date cursor, which is a UTC instant in the round-trip format, one space, then a source id.");

    public static bool TryParse([NotNullWhen(true)] string? cursor, out MigrationDateCursor position)
    {
        position = default;

        var separator = cursor?.IndexOf(' ') ?? -1;

        if (cursor is null || separator <= 0 || separator == cursor.Length - 1)
        {
            return false;
        }

        if (!DateTime.TryParseExact(cursor.AsSpan(0, separator), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) || at.Kind != DateTimeKind.Utc)
        {
            return false;
        }

        position = new MigrationDateCursor(at, cursor[(separator + 1)..]);
        return true;
    }
}
