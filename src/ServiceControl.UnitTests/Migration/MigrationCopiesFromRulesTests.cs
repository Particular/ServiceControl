#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Globalization;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationCopiesFromRulesTests
{
    static readonly DateTime HostOpened = new(2026, 11, 18, 1, 12, 40, DateTimeKind.Utc);
    static readonly DateTime Now = new(2026, 11, 18, 2, 15, 42, DateTimeKind.Utc);
    static readonly TimeSpan EventRetention = TimeSpan.FromDays(14);
    static readonly DateTime Earliest = new(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc);

    static MigrationCheckpoint Row(string categoryId, MigrationCategoryState state, DateTime? startedAt = null, DateTime? copiesFrom = null) =>
        new(categoryId, state, null, 0, 0, null, null, startedAt, null, null, null)
        {
            StartedWindowSeconds = copiesFrom is null ? null : MigrationCopiesFromRules.WindowFor(startedAt!.Value, copiesFrom).WindowSeconds
        };

    [Test]
    public void A_background_row_can_change_while_the_copy_is_copying()
    {
        var row = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, HostOpened);

        Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Copying, row), Is.Null);
    }

    [Test]
    public void An_abandoned_row_is_locked_while_another_category_still_copies()
    {
        var row = Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Abandoned, HostOpened);

        Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Copying, row), Is.EqualTo(MigrationCopiesFromLock.CategoryAbandoned), "abandoned is final, so no date could ever apply");
    }

    [TestCase(MigrationCategoryState.Halted)]
    [TestCase(MigrationCategoryState.CompleteWithErrors)]
    public void A_failed_row_that_cannot_be_retried_is_locked(MigrationCategoryState state)
    {
        var row = Row(MigrationCategoryIds.EventLog, state, HostOpened);

        Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Failed, row), Is.EqualTo(MigrationCopiesFromLock.CategoryFailed), "a Failed event log waits for an abandon, so a new date would never take effect");
    }

    [Test]
    public void A_failed_row_that_can_be_retried_is_changeable()
    {
        var row = Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Halted, HostOpened);

        Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Failed, row), Is.Null, "a retry keeps the date, so it applies after the retry");
    }

    [Test]
    public void A_category_with_no_row_is_locked_because_its_start_takes_the_date() =>
        Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Copying, null), Is.EqualTo(MigrationCopiesFromLock.CategoryNotStarted));

    [Test]
    public void The_phase_lock_comes_before_the_row_lock()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Finished, Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Abandoned)), Is.EqualTo(MigrationCopiesFromLock.CopyFinished));
            Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Cancelling, Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted)), Is.EqualTo(MigrationCopiesFromLock.CopyCancelling));
            Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.Finished, null), Is.EqualTo(MigrationCopiesFromLock.CopyFinished));
        }
    }

    [Test]
    public void An_acknowledged_copy_locks_every_row_it_left()
    {
        var row = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete, HostOpened, Earliest);

        Assert.That(MigrationCopiesFromRules.Lock(MigrationCopyPhase.None, row), Is.EqualTo(MigrationCopiesFromLock.CopyFinished));
    }

    [Test]
    public void The_earliest_date_is_the_start_of_the_utc_day_one_retention_period_ago()
    {
        Assert.That(MigrationCopiesFromRules.Earliest(EventRetention, Now, MigrationCopiesFromRules.Latest(HostOpened)), Is.EqualTo(Earliest));
    }

    [Test]
    public void The_latest_date_is_the_host_opening_truncated_to_the_second()
    {
        var latest = MigrationCopiesFromRules.Latest(HostOpened.AddTicks(9876543));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(latest, Is.EqualTo(HostOpened), "the marker carries ticks, and a request truncated to the second would otherwise land below its own bound");
            Assert.That(latest!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(MigrationCopiesFromRules.Latest(null), Is.Null);
        }
    }

    [Test]
    public void The_earliest_date_never_passes_the_latest_and_stays_at_whole_seconds()
    {
        var latest = MigrationCopiesFromRules.Latest(HostOpened.AddTicks(4321));

        var earliest = MigrationCopiesFromRules.Earliest(TimeSpan.FromHours(1), HostOpened.AddDays(2), latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(earliest, Is.EqualTo(HostOpened), "every row RavenDB holds is past the retention period by now, and the only date left is the latest");
            Assert.That(earliest!.Value.Ticks % TimeSpan.TicksPerSecond, Is.Zero);
        }
    }

    [Test]
    public void The_latest_date_is_accepted_once_the_earliest_is_capped_at_it()
    {
        var hostOpenedAt = HostOpened.AddTicks(1234567);

        var refusal = MigrationCopiesFromRules.Refusal(MigrationCategoryIds.EventLog, MigrationCopiesFromRules.Latest(hostOpenedAt), TimeSpan.FromHours(1), hostOpenedAt, hostOpenedAt.AddDays(2));

        Assert.That(refusal, Is.Null, "a date at the latest stops the walk, which stays possible after the earliest has caught up with it");
    }

    [Test]
    public void A_date_after_the_latest_is_refused()
    {
        var refusal = MigrationCopiesFromRules.Refusal(MigrationCategoryIds.EventLog, HostOpened.AddSeconds(1), EventRetention, HostOpened.AddTicks(5), Now);

        Assert.That(refusal, Is.EqualTo("EventLog can copy from 2026-11-18T01:12:40Z at the latest, when ServiceControl first opened on SQL. RavenDB holds no newer rows."));
    }

    [Test]
    public void A_future_date_is_refused_before_any_host_opened()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationCopiesFromRules.Refusal(MigrationCategoryIds.EventLog, Now.AddSeconds(1), EventRetention, null, Now), Is.EqualTo("The date must not be in the future."));
            Assert.That(MigrationCopiesFromRules.Refusal(MigrationCategoryIds.EventLog, Now, EventRetention, null, Now), Is.Null);
        }
    }

    [Test]
    public void A_date_before_the_earliest_is_refused()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationCopiesFromRules.Refusal(MigrationCategoryIds.EventLog, Earliest.AddSeconds(-1), EventRetention, HostOpened, Now),
                Is.EqualTo("EventLog can copy from 2026-11-04T00:00:00Z at the earliest. Older rows are past its retention period, so SQL deletes them soon after they are copied."));
            Assert.That(MigrationCopiesFromRules.Refusal(MigrationCategoryIds.EventLog, Earliest, EventRetention, HostOpened, Now), Is.Null);
        }
    }

    [Test]
    public void No_lower_bound_is_refused_for_a_category_with_a_retention_period()
    {
        Assert.That(MigrationCopiesFromRules.Refusal(MigrationCategoryIds.EventLog, null, EventRetention, HostOpened, Now),
            Is.EqualTo("EventLog needs a date, because SQL keeps its rows only for its retention period. Choose 2026-11-04T00:00:00Z or later."));
    }

    [Test]
    public void The_lower_bound_is_a_date_on_a_row_started_with_one_and_none_otherwise()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationCopiesFromRules.LowerBound(Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, HostOpened, Earliest)), Is.EqualTo(MigrationLowerBound.Date));
            Assert.That(MigrationCopiesFromRules.LowerBound(Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, HostOpened)), Is.EqualTo(MigrationLowerBound.None));
            Assert.That(MigrationCopiesFromRules.LowerBound(Row(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.NotStarted, HostOpened)), Is.EqualTo(MigrationLowerBound.None));
        }
    }

    [Test]
    public void A_window_is_the_whole_seconds_from_the_date_to_the_start_at_whole_seconds()
    {
        var (startedAt, windowSeconds) = MigrationCopiesFromRules.WindowFor(HostOpened.AddTicks(9876543), Earliest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startedAt, Is.EqualTo(HostOpened));
            Assert.That(startedAt.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(windowSeconds, Is.EqualTo((long)(HostOpened - Earliest).TotalSeconds));
            Assert.That(startedAt.AddSeconds(-windowSeconds!.Value), Is.EqualTo(Earliest), "the row gives back the date it was asked to store");
        }
    }

    [Test]
    public void No_lower_bound_stores_no_window() =>
        Assert.That(MigrationCopiesFromRules.WindowFor(HostOpened, null), Is.EqualTo((HostOpened, (long?)null)));

    [Test]
    public void A_date_after_the_start_cannot_be_stored_as_a_window() =>
        Assert.That(() => MigrationCopiesFromRules.WindowFor(HostOpened, HostOpened.AddSeconds(1)), Throws.InstanceOf<ArgumentOutOfRangeException>());

    [Test]
    public void No_lower_bound_is_unchanged_only_on_a_row_without_one()
    {
        var withDate = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, HostOpened, Earliest);
        var withoutDate = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, HostOpened);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationCopiesFromRules.IsUnchanged(withDate, null), Is.False);
            Assert.That(MigrationCopiesFromRules.IsUnchanged(withoutDate, null), Is.True);
            Assert.That(MigrationCopiesFromRules.IsUnchanged(withoutDate, Earliest), Is.False);
        }
    }

    [Test]
    public void Dates_are_compared_at_whole_seconds()
    {
        var row = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, HostOpened, Earliest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MigrationCopiesFromRules.IsUnchanged(row, Earliest.AddMilliseconds(999)), Is.True);
            Assert.That(MigrationCopiesFromRules.IsUnchanged(row, Earliest.AddSeconds(1)), Is.False);
        }
    }

    [Test]
    public void An_offset_request_is_normalized_to_utc_at_whole_seconds()
    {
        var bound = DateTimeOffset.Parse("2026-10-01T02:00:00.75+02:00", CultureInfo.InvariantCulture).LocalDateTime;

        var normalized = MigrationCopiesFromRules.Normalize(bound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(normalized, Is.EqualTo(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)));
            Assert.That(normalized!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(MigrationCopiesFromRules.Normalize(null), Is.Null);
            Assert.That(() => MigrationCopiesFromRules.Normalize(new DateTime(2026, 10, 1)), Throws.ArgumentException, "a date without a zone is refused, never guessed");
        }
    }
}
