namespace ServiceControl.Migration.AcceptanceTests;

using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Api.Contracts;
using ServiceControl.Persistence.DataMigration;
using MigrationCategoryKind = ServiceControl.Persistence.DataMigration.MigrationCategoryKind;
using MigrationLowerBound = ServiceControl.Api.Contracts.MigrationLowerBound;

[TestFixture]
[NonParallelizable]
class When_a_background_category_date_is_changed_from_the_api : MigrationApiAcceptanceTest
{
    [Test]
    public async Task A_changed_date_is_stored_on_the_checkpoint_row_moves_the_etag_and_shows_in_the_activity_feed()
    {
        var today = DateTime.UtcNow.Date;
        var storedDate = today.AddDays(-10);
        var cursorAt = today.AddDays(-2).AddHours(3);
        var laterDate = today.AddDays(-5);

        await SeedRequiredCategoriesComplete();
        await SeedCheckpoint(StartedEventLog(MigrationCategoryState.Paused, storedDate, cursorAt));

        // The copier starts every optional category that has no row, and the phase is Copying until those finish. Only the paused EventLog row is under test.
        var otherOptionalCategories = MigrationCategoryRegistry.All
            .Where(category => category.Kind == MigrationCategoryKind.Optional && category.Id != MigrationCategoryIds.EventLog)
            .Select(category => category.Id)
            .ToArray();
        await RunHostUntilTheApiAnswers(builder => builder.MakeMigrationCategoriesUncopyable(otherOptionalCategories));

        var before = await GetStatus();
        var rowBefore = await ReadCheckpoint(MigrationCategoryIds.EventLog);
        var change = await ChangeCopiesFrom(MigrationCategoryIds.EventLog, laterDate);
        var after = await GetStatus();
        var row = await ReadCheckpoint(MigrationCategoryIds.EventLog);
        var items = await MigrationEventLogItems(nameof(MigrationCopiesFromChanged));
        var repeat = await ChangeCopiesFrom(MigrationCategoryIds.EventLog, laterDate);
        var rowAfterRepeat = await ReadCheckpoint(MigrationCategoryIds.EventLog);

        var rangeBefore = Category(before.Status, MigrationCategoryIds.EventLog).CopyRange;
        var rangeAfter = Category(change.Body.Status, MigrationCategoryIds.EventLog).CopyRange;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Status.Phase, Is.EqualTo(MigrationPhase.Paused), "the copier leaves a paused row alone, and its date still changes");
            Assert.That(rangeBefore.LowerBound, Is.EqualTo(MigrationLowerBound.Date));
            Assert.That(rangeBefore.CopiesFrom, Is.EqualTo(storedDate));
            Assert.That(rangeBefore.CopiedBackTo, Is.EqualTo(cursorAt), "the walk position comes from the date cursor on the row");
            Assert.That(rangeBefore.Changeable, Is.True);

            Assert.That(change.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(change.Body.Outcome, Is.EqualTo(MigrationCopiesFromOutcome.Changed));
            Assert.That(change.Body.Reason, Is.Null);
            Assert.That(rangeAfter.CopiesFrom, Is.EqualTo(laterDate), "the response carries the status after the change");

            Assert.That(row.CopiesFrom, Is.EqualTo(laterDate), "the row keeps the date as a window back from its start");
            Assert.That(row.StartedAt, Is.EqualTo(rowBefore.StartedAt), "a new date moves the window, not the start it counts back from");
            Assert.That(row.State, Is.EqualTo(MigrationCategoryState.Paused));
            Assert.That(row.Cursor, Is.EqualTo(rowBefore.Cursor), "a later date keeps where the walk got to");
            Assert.That(row.CopiedCount, Is.EqualTo(rowBefore.CopiedCount), "a later date keeps the rows already copied");
            Assert.That(row.Version, Is.GreaterThan(rowBefore.Version));
            Assert.That(after.ETag, Is.Not.EqualTo(before.ETag), "the row's version is part of the tag");

            Assert.That(items.Select(item => item.Description), Does.Contain(
                $"The background data migration of EventLog copies from {InTheActivityFeed(laterDate)} instead of {InTheActivityFeed(storedDate)}. Any rows already copied from before {InTheActivityFeed(laterDate)} are not removed."));

            Assert.That(repeat.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(repeat.Body.Outcome, Is.EqualTo(MigrationCopiesFromOutcome.Unchanged), "sending the stored date again changes nothing");
            Assert.That(rowAfterRepeat.Version, Is.EqualTo(row.Version), "an unchanged date writes nothing");
        }
    }

    static MigrationCheckpoint StartedEventLog(MigrationCategoryState state, DateTime copiesFrom, DateTime cursorAt)
    {
        var started = MigrationOperatorCommands.StartRow(MigrationCategoryIds.EventLog, DateTime.UtcNow.AddDays(-1), copiesFrom);

        return started with
        {
            State = state,
            Cursor = new MigrationDateCursor(cursorAt, "EventLogItems/120").ToString(),
            CopiedCount = 120,
            LastProgressAt = started.StartedAt
        };
    }

    static string InTheActivityFeed(DateTime value) => value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
