namespace ServiceControl.UnitTests.Migration;

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using ServiceControl.EventLog;
using ServiceControl.Migration;
using ServiceControl.Migration.EventLog;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationEventLogMappingTests
{
    static readonly DateTime At = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);
    static readonly DateTime Midnight = new(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTime FromWindow = new(2026, 11, 4, 1, 12, 46, DateTimeKind.Utc);

    [TestCase(true, "The background data migration of EventLog started, copying from 2026-11-04 00:00:00 UTC.")]
    [TestCase(false, "The background data migration of EventLog started.")]
    public void A_start_is_an_info_item_naming_the_date_it_copies_from(bool withDate, string description)
    {
        var item = new MigrationCategoryStartedDefinition().Apply(new MigrationCategoryStarted
        {
            StartedAt = At,
            CategoryId = MigrationCategoryIds.EventLog,
            CopiesFrom = withDate ? Midnight : null
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Category, Is.EqualTo("Migration"));
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationCategoryStarted)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Info));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo(description));
            Assert.That(item.RelatedTo, Is.Empty);
        }
    }

    [Test]
    public void An_acknowledge_is_an_info_item()
    {
        var item = new MigrationAcknowledgedDefinition().Apply(new MigrationAcknowledged { AcknowledgedAt = At });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Category, Is.EqualTo("Migration"));
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationAcknowledged)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Info));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo("The finished data migration was acknowledged."));
        }
    }

    [Test]
    public void A_pause_is_an_info_item_saying_retention_goes_on()
    {
        var item = new MigrationCategoryPausedDefinition().Apply(new MigrationCategoryPaused { PausedAt = At, CategoryId = MigrationCategoryIds.EventLog });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationCategoryPaused)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Info));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog was paused."));
        }
    }

    [Test]
    public void A_resume_is_an_info_item_naming_the_category()
    {
        var item = new MigrationCategoryResumedDefinition().Apply(new MigrationCategoryResumed { ResumedAt = At, CategoryId = MigrationCategoryIds.EventLog });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationCategoryResumed)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Info));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog was resumed."));
        }
    }

    [Test]
    public void A_retry_is_an_info_item_saying_the_category_is_read_again()
    {
        var item = new MigrationCategoryRetriedDefinition().Apply(new MigrationCategoryRetried { RetriedAt = At, CategoryId = MigrationCategoryIds.ArchivedAndResolvedFailedMessages });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationCategoryRetried)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Info));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo("The background data migration of ArchivedAndResolvedFailedMessages was retried."));
        }
    }

    [Test]
    public void An_abandon_is_a_warning_saying_what_was_copied_stays()
    {
        var item = new MigrationCategoryAbandonedDefinition().Apply(new MigrationCategoryAbandoned
        {
            AbandonedAt = At,
            CategoryId = MigrationCategoryIds.EventLog,
            AbandonedCategoryIds = [MigrationCategoryIds.EventLog],
            CopiedCount = 1200,
            SkippedCount = 3
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationCategoryAbandoned)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog was abandoned after copying 1200 rows."));
        }
    }

    [TestCase(1, "GroupComments was abandoned too, because it needs its data.")]
    [TestCase(2, "GroupComments, SomeOtherCategory were abandoned too, because they need its data.")]
    public void An_abandon_names_the_categories_that_needed_its_data(int dependants, string ending)
    {
        string[] abandoned = [MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments, "SomeOtherCategory"];

        var item = new MigrationCategoryAbandonedDefinition().Apply(new MigrationCategoryAbandoned
        {
            AbandonedAt = At,
            CategoryId = MigrationCategoryIds.UnresolvedFailedMessages,
            AbandonedCategoryIds = abandoned[..(dependants + 1)],
            CopiedCount = 10
        });

        Assert.That(item.Description, Does.EndWith(ending));
    }

    [Test]
    public void A_cancel_is_a_warning_naming_what_was_abandoned_and_what_the_instance_keeps()
    {
        var item = new MigrationCancelledDefinition().Apply(new MigrationCancelled
        {
            CancelledAt = At,
            AbandonedCategoryIds = [MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages],
            CopiedCount = 184233,
            SkippedCount = 12
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Category, Is.EqualTo("Migration"));
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationCancelled)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Warning));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo("The data migration was cancelled: EventLog, ArchivedAndResolvedFailedMessages abandoned after copying 184233 rows."));
            Assert.That(item.RelatedTo, Is.Empty);
        }
    }

    [Test]
    public void A_later_date_is_an_info_item_saying_copied_rows_stay()
    {
        var item = new MigrationCopiesFromChangedDefinition().Apply(Change(previous: FromWindow, next: new DateTime(2026, 11, 12, 0, 0, 0, DateTimeKind.Utc)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Category, Is.EqualTo("Migration"));
            Assert.That(item.EventType, Is.EqualTo(nameof(MigrationCopiesFromChanged)));
            Assert.That(item.Severity, Is.EqualTo(Severity.Info));
            Assert.That(item.RaisedAt, Is.EqualTo(At));
            Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog copies from 2026-11-12 00:00:00 UTC instead of 2026-11-04 01:12:46 UTC. Any rows already copied from before 2026-11-12 00:00:00 UTC are not removed."));
            Assert.That(item.RelatedTo, Is.Empty);
        }
    }

    [Test]
    public void A_later_date_after_no_lower_bound_names_every_row_ravendb_still_holds()
    {
        var item = new MigrationCopiesFromChangedDefinition().Apply(Change(previous: null, next: Midnight));

        Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog copies from 2026-11-04 00:00:00 UTC instead of all rows. Any rows already copied from before 2026-11-04 00:00:00 UTC are not removed."));
    }

    [Test]
    public void An_earlier_date_is_an_info_item_saying_the_copy_continues_further_back()
    {
        var item = new MigrationCopiesFromChangedDefinition().Apply(Change(previous: FromWindow, next: Midnight));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Severity, Is.EqualTo(Severity.Info));
            Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog copies from 2026-11-04 00:00:00 UTC instead of 2026-11-04 01:12:46 UTC."));
        }
    }

    [Test]
    public void A_reopened_category_is_named_as_copying_again()
    {
        var item = new MigrationCopiesFromChangedDefinition().Apply(Change(previous: FromWindow, next: Midnight, reopened: true));

        Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog copies from 2026-11-04 00:00:00 UTC instead of 2026-11-04 01:12:46 UTC. EventLog was Done and copies again."));
    }

    [Test]
    public void A_failed_category_says_the_date_applies_after_a_retry()
    {
        var item = new MigrationCopiesFromChangedDefinition().Apply(Change(previous: FromWindow, next: Midnight, waitsForRetry: true, categoryId: MigrationCategoryIds.ArchivedAndResolvedFailedMessages));

        Assert.That(item.Description, Is.EqualTo("The background data migration of ArchivedAndResolvedFailedMessages copies from 2026-11-04 00:00:00 UTC instead of 2026-11-04 01:12:46 UTC. ArchivedAndResolvedFailedMessages is Failed, so the new date applies after it is retried."));
    }

    [Test]
    public void No_lower_bound_reads_as_every_row_ravendb_still_holds()
    {
        var item = new MigrationCopiesFromChangedDefinition().Apply(Change(previous: FromWindow, next: null));

        Assert.That(item.Description, Is.EqualTo("The background data migration of EventLog copies every row instead of stopping at 2026-11-04 01:12:46 UTC."));
    }

    [SetCulture("ar-SA")]
    [Test]
    public void Dates_read_the_same_in_every_culture()
    {
        var item = new MigrationCopiesFromChangedDefinition().Apply(Change(previous: FromWindow, next: Midnight));

        Assert.That(item.Description, Does.Contain("2026-11-04 00:00:00 UTC instead of 2026-11-04 01:12:46 UTC"), "the feed is read by operators in many cultures, and the API's dates are invariant too");
    }

    static MigrationCopiesFromChanged Change(DateTime? previous, DateTime? next, bool reopened = false, bool waitsForRetry = false, string categoryId = MigrationCategoryIds.EventLog) => new()
    {
        ChangedAt = At,
        CategoryId = categoryId,
        PreviousCopiesFrom = previous,
        CopiesFrom = next,
        Reopened = reopened,
        WaitsForRetry = waitsForRetry
    };

    [Test]
    public void The_component_registers_a_mapping_for_every_migration_event()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        new MigrationComponent().Configure(null, null, builder);
        using var services = builder.Services.BuildServiceProvider();

        var mappings = new EventLogMappings(services.GetServices<IEventLogMappingDefinition>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mappings.HasMapping(new MigrationCategoryStarted()), Is.True);
            Assert.That(mappings.HasMapping(new MigrationCategoryPaused()), Is.True, "a pause the feed cannot show is a pause the operator cannot see from ServicePulse");
            Assert.That(mappings.HasMapping(new MigrationCategoryResumed()), Is.True);
            Assert.That(mappings.HasMapping(new MigrationCategoryRetried()), Is.True);
            Assert.That(mappings.HasMapping(new MigrationCategoryAbandoned()), Is.True);
            Assert.That(mappings.HasMapping(new MigrationCancelled()), Is.True);
            Assert.That(mappings.HasMapping(new MigrationAcknowledged()), Is.True);
            Assert.That(mappings.HasMapping(new MigrationCopiesFromChanged()), Is.True, "a date change is the only record of what range an administrator chose");
        }
    }
}
