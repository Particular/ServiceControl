#nullable enable

namespace ServiceControl.Persistence.RavenDB.DataMigration;

using System;
using Raven.Client.Documents.Commands;

/// <summary>
/// The index field a newest-first walk orders and compares by, and how to read the same instant from each streamed
/// document for the cursor. A ticks field is a long that RavenDB compares exactly. A date field is a DateTime that RavenDB
/// orders as its round-trip text and matches on one instant with a between clause.
/// </summary>
sealed class NewestFirstField<TDocument>
{
    NewestFirstField(string name, bool isTicks, Func<StreamResult<TDocument>, DateTime> walkDateOf)
    {
        Name = name;
        IsTicks = isTicks;
        this.walkDateOf = walkDateOf;
    }

    /// <summary>The field's name in the index.</summary>
    public string Name { get; }

    /// <summary>Whether the index holds the instant as ticks in a long, rather than as a DateTime.</summary>
    public bool IsTicks { get; }

    /// <summary>The walk date of a streamed document, in UTC, which must equal what the index holds for it.</summary>
    public DateTime WalkDateOf(StreamResult<TDocument> result) => walkDateOf(result);

    public static NewestFirstField<TDocument> Ticks(string name, Func<StreamResult<TDocument>, long> ticksOf) =>
        new(name, isTicks: true, result => new DateTime(ticksOf(result), DateTimeKind.Utc));

    public static NewestFirstField<TDocument> Date(string name, Func<StreamResult<TDocument>, DateTime> dateOf) =>
        new(name, isTicks: false, result => AsUtc(dateOf(result)));

    // ServiceControl writes these dates as UTC, so a value RavenDB hands back without a kind is UTC too.
    static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => throw new ArgumentOutOfRangeException(nameof(value), value.Kind, "A DateTime has no other kind.")
    };

    readonly Func<StreamResult<TDocument>, DateTime> walkDateOf;
}
