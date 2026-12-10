#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationDateCursorTests
{
    [Test]
    public void Round_trips_ticks_and_an_id_holding_spaces()
    {
        var cursor = new MigrationDateCursor(new DateTime(2026, 11, 3, 10, 15, 0, DateTimeKind.Utc).AddTicks(1234567), "Event Log Items/12 34");

        var text = cursor.ToString();
        var parsed = MigrationDateCursor.Parse(text);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Is.EqualTo("2026-11-03T10:15:00.1234567Z Event Log Items/12 34"), "the instant, one space, then the id as the source wrote it");
            Assert.That(parsed, Is.EqualTo(cursor), "a resume needs the exact tick, or rows on the cursor's instant repeat or go missing");
            Assert.That(parsed.At.Kind, Is.EqualTo(DateTimeKind.Utc));
        }
    }

    [Test]
    public void Refuses_a_local_instant()
    {
        var instant = new DateTime(2026, 11, 3, 10, 15, 0, DateTimeKind.Local);
        var text = instant.ToString("O") + " EventLogItems/1";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => new MigrationDateCursor(instant, "EventLogItems/1"), Throws.ArgumentException, "a cursor written in another zone would resume at the wrong instant");
            Assert.That(() => MigrationDateCursor.Parse(text), Throws.TypeOf<FormatException>());
            Assert.That(MigrationDateCursor.TryParse(text, out _), Is.False);
        }
    }

    [TestCase("EventLogItems/1234")]
    [TestCase("Known Endpoints/1234")]
    [TestCase("2026-11-03T10:15:00.0000000Z")]
    [TestCase("2026-11-03T10:15:00.0000000Z ")]
    [TestCase(" EventLogItems/1234")]
    [TestCase("")]
    [TestCase(null)]
    public void TryParse_returns_false_for_a_document_id_cursor(string? cursor)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationDateCursor.TryParse(cursor, out var position), Is.False, "the status view shows no copied-back date for any other cursor");
            Assert.That(position, Is.EqualTo(default(MigrationDateCursor)));
        }
    }
}
