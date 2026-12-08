namespace ServiceControl.Migration.AcceptanceTests;

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.EventLog;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.Infrastructure;

[TestFixture]
[NonParallelizable]
class EventLogMigrationTests : MigrationAcceptanceTest
{
    [Test]
    public async Task Copies_the_items_raised_inside_the_window_counted_back_from_when_the_copy_started()
    {
        var now = DateTime.UtcNow;

        await SeedSource(
            Item("an hour old", now.AddHours(-1)),
            Item("an hour inside", now.AddDays(-2).AddHours(1)),
            Item("an hour outside", now.AddDays(-2).AddHours(-1)));
        await SeedCheckpoint(new MigrationCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted, null, 0, 0, null, null, null, null, null, null)
        {
            StartedWindowSeconds = (long)TimeSpan.FromDays(2).TotalSeconds
        });

        var result = await CopyCategory(MigrationCategoryIds.EventLog);

        var shown = (await EventLogDataStore.GetEventLogItems(new PagingInfo())).Results;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Copied, Is.EqualTo(2));
            Assert.That(result.Skipped, Is.Zero, "an item outside the window is outside the category, not a skip");
            Assert.That(shown.Select(item => item.Description), Is.EquivalentTo(new[] { "an hour old", "an hour inside" }));
            Assert.That(shown.Single(item => item.Description == "an hour old").RelatedTo, Is.EqualTo(new[] { "FailedMessages/1" }));
        }
    }

    static (string Id, object Document) Item(string description, DateTime raisedAt) =>
        ($"EventLogItem/MessageFailures/MessageFailed/{Guid.NewGuid()}",
            new EventLogItem { Description = description, Severity = Severity.Error, RaisedAt = raisedAt, RelatedTo = ["FailedMessages/1"], Category = "MessageFailures", EventType = "MessageFailed" });
}
