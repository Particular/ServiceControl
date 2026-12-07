namespace ServiceControl.Persistence.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using ServiceControl.EventLog;
using ServiceControl.Persistence.DataMigration;

class EventLogMigrationTargetTests : ErrorIngestionTestBase
{
    readonly TargetWarnings targetLog = new();

    public EventLogMigrationTargetTests()
    {
        var registerBase = RegisterServices;
        RegisterServices = services =>
        {
            registerBase(services);
            services.AddSingleton<ILoggerProvider>(targetLog);
        };
    }

    [SetUp]
    public Task OpenTarget() => Target.Open();

    IMigrationTarget Target => ServiceProvider.GetRequiredService<IMigrationTarget>();

    static readonly MigrationCategory Category = MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog)!;

    [Test]
    public async Task An_item_the_sweeper_would_delete_is_skipped_as_benign_and_the_sweeper_deletes_nothing_that_was_copied()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);

        var result = await Write(
            ("EventLogItem/MessageFailures/MessageFailed/1", Item("expired", Now.AddDays(-15))),
            ("EventLogItem/MessageFailures/MessageFailed/2", Item("on the cutoff", Now.AddDays(-14))),
            ("EventLogItem/MessageFailures/MessageFailed/3", Item("fresh", Now.AddDays(-1))));

        await EventLogDataStore.Add(Item("swept by the sweeper", Now.AddDays(-14).AddMinutes(-1)));
        await SetCheckpoint(Category.Id, MigrationCategoryState.Complete);
        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Copied, Is.EqualTo(2));
            Assert.That(result.SkippedRows.Select(row => row.SourceId), Is.EqualTo(new[] { "EventLogItem/MessageFailures/MessageFailed/1" }));
            Assert.That(result.SkipReasons[MigrationSkipReason.PastRetention], Is.EqualTo(1));
            Assert.That(MigrationSkipReason.PastRetention.IsBenign(), Is.True, "an expired item is a row the sweeper would delete anyway, so it is counted but never a fault");
            Assert.That(await Descriptions(), Does.Not.Contain("swept by the sweeper"), "the sweep deleted nothing, so the copied items surviving proves nothing");
            Assert.That(await Descriptions(), Is.EquivalentTo(new[] { "on the cutoff", "fresh" }), "the sweeper deleted a row the copy wrote, so the copy and the sweeper disagree on the cutoff");
            Assert.That(await Target.Count(Category), Is.EqualTo(2), "the target's count has to see what was copied");
        }
    }

    [Test]
    public async Task An_item_with_no_category_or_no_event_type_is_skipped_as_a_required_value_missing()
    {
        var result = await Write(
            ("EventLogItem/MessageFailures/MessageFailed/1", Item("no category", Now, category: null)),
            ("EventLogItem/MessageFailures/MessageFailed/2", Item("no event type", Now, eventType: null)),
            ("EventLogItem/MessageFailures/MessageFailed/3", Item("fresh", Now)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Copied, Is.EqualTo(1));
            Assert.That(result.SkipReasons[MigrationSkipReason.RequiredValueMissing], Is.EqualTo(2), "EventLogItems.Category and EventType are NOT NULL, and a throw would stop the category at this batch");
            Assert.That(await Descriptions(), Is.EqualTo(new[] { "fresh" }));
        }
    }

    [Test]
    public async Task An_expired_item_with_no_category_is_skipped_as_past_retention_not_as_a_missing_value()
    {
        EFSettings.EventsRetentionPeriod = TimeSpan.FromDays(14);

        var result = await Write(("EventLogItem/MessageFailures/MessageFailed/1", Item("expired and no category", Now.AddDays(-15), category: null)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.SkipReasons[MigrationSkipReason.PastRetention], Is.EqualTo(1));
            Assert.That(result.SkipReasons.GetValueOrDefault(MigrationSkipReason.RequiredValueMissing), Is.Zero, "a missing value on an item the sweeper would delete is not a fault");
        }
    }

    [Test]
    public async Task An_item_whose_category_is_longer_than_its_column_is_skipped_as_value_too_long_and_the_rest_copy()
    {
        var result = await Write(
            ("EventLogItem/MessageFailures/MessageFailed/1", Item("too long", Now, category: new string('c', 451))),
            ("EventLogItem/MessageFailures/MessageFailed/2", Item("fresh", Now)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Copied, Is.EqualTo(1));
            Assert.That(result.SkippedRows.Select(row => row.SourceId), Is.EqualTo(new[] { "EventLogItem/MessageFailures/MessageFailed/1" }));
            Assert.That(result.SkipReasons[MigrationSkipReason.ValueTooLong], Is.EqualTo(1), "one value longer than its column fails the whole statement, so it is skipped instead");
            Assert.That(await Descriptions(), Is.EqualTo(new[] { "fresh" }));
        }
    }

    [Test]
    public async Task The_first_batch_that_copies_items_says_once_that_the_database_gives_them_new_ids()
    {
        var first = await Write(("EventLogItem/MessageFailures/MessageFailed/1", Item("first", Now)));
        await Target.Write(
            Category,
            new MigrationBatch([new MigrationRow("EventLogItem/MessageFailures/MessageFailed/2", Item("second", Now), new Dictionary<string, object>())], "EventLogItem/MessageFailures/MessageFailed/2"),
            first.Saved);

        Assert.That(targetLog.Information, Has.Exactly(1).EqualTo($"Category {MigrationCategoryIds.EventLog}: the database gives the copied event log items new ids. Nothing in SQL refers to the ids they had in the source."),
            "one line per category says the ids changed, rather than one per row or per batch");
    }

    Task<MigrationWriteResult> Write(params (string Id, EventLogItem Item)[] rows) =>
        Target.Write(
            Category,
            new MigrationBatch([.. rows.Select(row => new MigrationRow(row.Id, row.Item, new Dictionary<string, object>()))], rows[^1].Id),
            new MigrationCheckpoint(Category.Id, MigrationCategoryState.InProgress, rows[^1].Id, 0, 0, null, null, null, null, null, null));

    Task<List<string>> Descriptions() =>
        Query(dbContext => dbContext.EventLogItems.AsNoTracking().Select(item => item.Description).ToListAsync());

    static EventLogItem Item(string description, DateTime raisedAt, string category = "MessageFailures", string eventType = "MessageFailed") =>
        new() { Description = description, Severity = Severity.Error, RaisedAt = raisedAt, RelatedTo = [], Category = category, EventType = eventType };
}
