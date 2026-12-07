#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Globalization;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationCheckpointRulesTests
{
    static readonly DateTime StartedTwoDaysAgo = new(2026, 9, 9, 10, 0, 0, DateTimeKind.Utc);

    static MigrationCheckpoint Checkpoint(string categoryId, MigrationCategoryState state, DateTime? startedAt = null, string? lastError = null) =>
        new(
            CategoryId: categoryId,
            State: state,
            Cursor: null,
            CopiedCount: 0,
            SkippedCount: 0,
            SourceTotal: null,
            SkipReasons: null,
            StartedAt: startedAt,
            LastProgressAt: null,
            SettledAt: null,
            LastError: lastError);

    [Test]
    public void CopiesFrom_is_the_start_minus_the_window() =>
        Assert.That((Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress, startedAt: StartedTwoDaysAgo) with { StartedWindowSeconds = 3600 }).CopiesFrom, Is.EqualTo(StartedTwoDaysAgo.AddHours(-1)));

    [Test]
    public void CopiesFrom_is_null_when_there_is_no_window() =>
        Assert.That(Checkpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.InProgress, startedAt: StartedTwoDaysAgo).CopiesFrom, Is.Null);

    [Test]
    public void CopiesFrom_throws_naming_the_category_when_there_is_a_window_but_no_start()
    {
        var checkpoint = Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted) with { StartedWindowSeconds = 3600 };

        var failure = Assert.Throws<InvalidOperationException>(() => _ = checkpoint.CopiesFrom);

        Assert.That(failure!.Message, Does.Contain(MigrationCategoryIds.ArchivedAndResolvedFailedMessages));
    }

    [TestCase(MigrationCategoryState.Complete)]
    [TestCase(MigrationCategoryState.Abandoned)]
    public void A_finished_category_is_not_outstanding(MigrationCategoryState state) =>
        Assert.That(Checkpoint(MigrationCategoryIds.KnownEndpoints, state).IsOutstanding(MigrationCategoryKind.Required, selected: true), Is.False);

    [TestCase(MigrationCategoryState.Halted)]
    [TestCase(MigrationCategoryState.CompleteWithErrors)]
    public void A_failed_category_is_outstanding(MigrationCategoryState state) =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, state, startedAt: StartedTwoDaysAgo).IsOutstanding(MigrationCategoryKind.Optional, selected: true), Is.True,
            "a Failed category waits for the operator, so it is not finished");

    [Test]
    public void An_optional_category_turned_off_before_it_started_is_not_outstanding() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted, lastError: "RavenDB unreachable").IsOutstanding(MigrationCategoryKind.Optional, selected: false), Is.False,
            "a window of 0 turns an optional category off until it starts, so its never-started row is not work left to do");

    [Test]
    public void An_optional_category_in_progress_is_outstanding_with_its_window_at_zero() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress).IsOutstanding(MigrationCategoryKind.Optional, selected: false), Is.True,
            "only a NotStarted row can be turned off by a window of 0, so a row in any other unfinished state is still work left to do");

    [Test]
    public void An_optional_category_selected_before_it_started_is_outstanding() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted).IsOutstanding(MigrationCategoryKind.Optional, selected: true), Is.True,
            "a window above 0 selects the category, so its never-started row is work the copy still has to do");

    [Test]
    public void An_optional_category_that_has_started_is_outstanding_with_its_window_at_zero() =>
        Assert.That(Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted, startedAt: StartedTwoDaysAgo).IsOutstanding(MigrationCategoryKind.Optional, selected: false), Is.True,
            "a retried row keeps StartedAt, and what it copied before is in the target, so only abandoning ends it");

    [Test]
    public void A_required_category_that_never_started_is_outstanding_whatever_the_selection() =>
        Assert.That(Checkpoint(MigrationCategoryIds.EndpointSettings, MigrationCategoryState.NotStarted).IsOutstanding(MigrationCategoryKind.Required, selected: false), Is.True,
            "the windows select optional categories only, and a run seeds a NotStarted row for every required category before copying the first");

    [Test]
    public void A_category_with_no_row_cannot_be_retried() =>
        Assert.That(((MigrationCheckpoint?)null).CanBeRetried(), Is.False,
            "with no row there is nothing to reset, so status must not offer a retry");

    static readonly DateTime Marker = new(2026, 11, 19, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public void A_window_without_a_start_has_no_copies_from_date_rather_than_throwing() =>
        Assert.That(MigrationCheckpointRules.CopiesFromOf(Row(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted) with { StartedWindowSeconds = 3600 }), Is.Null);

    [TestCase(null, "2026-11-10T00:00:00.0000000Z EventLogItems/1", MigrationCategoryState.InProgress, false, TestName = "No CopiesFrom is never exhausted")]
    [TestCase("2026-11-12T00:00:00Z", "EventLogItems/1", MigrationCategoryState.InProgress, false, TestName = "A document id cursor is never exhausted")]
    [TestCase("2026-11-12T00:00:00Z", "2026-11-12T00:00:00.0000000Z EventLogItems/1", MigrationCategoryState.InProgress, false, TestName = "A cursor on CopiesFrom still has rows on that instant")]
    [TestCase("2026-11-12T00:00:00Z", "2026-11-11T23:59:59.9999999Z EventLogItems/1", MigrationCategoryState.InProgress, true, TestName = "A cursor older than CopiesFrom is exhausted")]
    [TestCase("2026-11-12T00:00:00Z", "2026-11-11T00:00:00.0000000Z EventLogItems/1", MigrationCategoryState.Paused, false, TestName = "A paused row is not exhausted")]
    public void The_range_is_exhausted_only_when_a_date_cursor_is_older_than_CopiesFrom(string? copiesFrom, string? cursor, MigrationCategoryState state, bool exhausted)
    {
        var row = Row(MigrationCategoryIds.EventLog, state) with
        {
            Cursor = cursor,
            StartedAt = Marker,
            StartedWindowSeconds = copiesFrom is null ? null : (Marker.Ticks - DateTime.Parse(copiesFrom, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).Ticks) / TimeSpan.TicksPerSecond
        };

        Assert.That(MigrationCheckpointRules.RangeIsExhausted(row), Is.EqualTo(exhausted));
    }

    static MigrationCheckpoint Row(string categoryId, MigrationCategoryState state) =>
        new(categoryId, state, null, 0, 0, null, null, null, null, null, null);
}
