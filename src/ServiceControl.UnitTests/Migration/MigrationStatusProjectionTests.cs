#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ServiceControl.Migration;
using ServiceControl.Migration.Api;
using ServiceControl.Persistence.DataMigration;
using Contracts = ServiceControl.Api.Contracts;

[TestFixture]
class MigrationStatusProjectionTests
{
    static readonly DateTime StartedAt = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);
    static readonly DateTime Now = StartedAt.AddHours(3);
    static readonly MigrationCopierSnapshot Idle = new(MigrationCopierRunState.Idle, null, null, null, null);
    static readonly string[] EveryCategory = [.. MigrationCategoryRegistry.All.Select(category => category.Id)];

    static TimeSpan? Retention(string categoryId) => MigrationCopiesFromRules.RetentionFor(categoryId, TimeSpan.FromDays(14), TimeSpan.FromDays(10));

    [Test]
    public void Categories_come_required_by_order_then_optional_by_order_then_unknown_ids_by_name()
    {
        var status = Build(
        [
            Row("ZetaFromANewerBuild", MigrationCategoryState.Complete),
            Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete),
            Row("AlphaFromANewerBuild", MigrationCategoryState.Complete),
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete),
            Row(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete)
        ]);

        Assert.That(status.Categories.Select(category => category.CategoryId), Is.EqualTo(new[]
        {
            MigrationCategoryIds.KnownEndpoints,
            MigrationCategoryIds.UnresolvedFailedMessages,
            MigrationCategoryIds.GroupComments,
            MigrationCategoryIds.EventLog,
            MigrationCategoryIds.ArchivedAndResolvedFailedMessages,
            "AlphaFromANewerBuild",
            "ZetaFromANewerBuild"
        }));
    }

    [Test]
    public void A_row_under_an_id_this_build_does_not_know_has_no_kind_order_or_predecessor_and_counts_as_required()
    {
        var status = Build([Row("SomethingFromANewerBuild", MigrationCategoryState.InProgress) with { Version = 3 }]);
        var category = Single(status, "SomethingFromANewerBuild");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(category.Kind, Is.Null);
            Assert.That(category.Order, Is.Null);
            Assert.That(category.MustFollow, Is.Null);
            Assert.That(category.Copyable, Is.False);
            Assert.That(category.OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Copying));
            Assert.That(status.Required.Total, Is.EqualTo(1), "the startup gate treats an unknown row as required, and the counts must agree with it");
            Assert.That(category.AvailableActions, Is.Empty);
            Assert.That((status.Optional.Total, status.Optional.NotStarted), Is.EqualTo((4, 4)));
            Assert.That(status.Phase, Is.EqualTo(Contracts.MigrationPhase.NotStarted), "the unknown row is not an optional category, so every optional category is still to start");
        }
    }

    [Test]
    public void Counts_fold_the_rows_per_kind()
    {
        var status = Build(
        [
            Row(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete),
            Row(MigrationCategoryIds.EndpointSettings, MigrationCategoryState.Complete),
            Row(MigrationCategoryIds.MessageRedirects, MigrationCategoryState.Abandoned),
            Row(MigrationCategoryIds.Subscriptions, MigrationCategoryState.Halted),
            Row(MigrationCategoryIds.NotificationSettings, MigrationCategoryState.Blocked),
            Row("SomethingFromANewerBuild", MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Paused),
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.CompleteWithErrors),
            Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted)
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((status.Required.Total, status.Required.Done, status.Required.Abandoned, status.Required.Failed, status.Required.Copying), Is.EqualTo((6, 2, 1, 1, 2)),
                "the unknown row and the blocked row both count as copying under required");
            Assert.That((status.Optional.Total, status.Optional.NotStarted, status.Optional.Done, status.Optional.Abandoned, status.Optional.Failed, status.Optional.Copying, status.Optional.Waiting, status.Optional.Paused), Is.EqualTo((4, 1, 0, 0, 1, 0, 1, 1)),
                "a started row the copier is not on counts as waiting, and only a category with no row is not started");
        }
    }

    [Test]
    public void Only_the_category_the_running_copier_is_on_reports_copying()
    {
        var copier = new MigrationCopierSnapshot(MigrationCopierRunState.Running, MigrationCategoryIds.EventLog, StartedAt, null, null);

        var status = Build(
        [
            Row(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Blocked),
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.NotStarted)
        ], copier: copier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Single(status, MigrationCategoryIds.EventLog).OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Copying));
            Assert.That(Single(status, MigrationCategoryIds.UnresolvedFailedMessages).OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Waiting));
            Assert.That(Single(status, MigrationCategoryIds.GroupComments).OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Waiting));
            Assert.That(Single(status, MigrationCategoryIds.ArchivedAndResolvedFailedMessages).OperatorState, Is.EqualTo(Contracts.MigrationOperatorState.Waiting));
            Assert.That((status.Optional.Copying, status.Optional.Waiting), Is.EqualTo((1, 3)));
        }
    }

    [TestCase(MigrationCopierRunState.Idle)]
    [TestCase(MigrationCopierRunState.Stopping)]
    [TestCase(MigrationCopierRunState.Stopped)]
    public void No_category_reports_copying_while_the_copier_is_not_running(MigrationCopierRunState runState)
    {
        var copier = new MigrationCopierSnapshot(runState, MigrationCategoryIds.EventLog, StartedAt, null, null);

        var status = Build(
        [
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Blocked)
        ], copier: copier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Categories.Where(category => category.Kind == Contracts.MigrationCategoryKind.Optional).Select(category => category.OperatorState), Does.Not.Contain(Contracts.MigrationOperatorState.Copying));
            Assert.That((status.Optional.Copying, status.Optional.Waiting), Is.EqualTo((0, 2)));
        }
    }

    [Test]
    public void No_category_reports_copying_while_the_running_copier_is_between_categories()
    {
        var copier = new MigrationCopierSnapshot(MigrationCopierRunState.Running, null, StartedAt, null, null);

        var status = Build([Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress)], copier: copier);

        Assert.That((status.Optional.Copying, status.Optional.Waiting), Is.EqualTo((0, 1)));
    }

    [Test]
    public void A_waiting_category_offers_the_actions_and_the_phase_a_copying_one_does()
    {
        var copier = new MigrationCopierSnapshot(MigrationCopierRunState.Running, MigrationCategoryIds.EventLog, StartedAt, null, null);

        var status = Build(
        [
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.InProgress)
        ], copier: copier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Single(status, MigrationCategoryIds.GroupComments).AvailableActions, Is.EqualTo(Single(status, MigrationCategoryIds.EventLog).AvailableActions));
            Assert.That(Single(status, MigrationCategoryIds.GroupComments).AvailableActions, Is.EqualTo(new[] { Contracts.MigrationAction.Pause, Contracts.MigrationAction.Abandon }));
            Assert.That(status.Phase, Is.EqualTo(Contracts.MigrationPhase.Copying));
        }
    }

    [Test]
    public void A_blocked_category_has_no_error()
    {
        var status = Build([Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Blocked)]);
        var category = Single(status, MigrationCategoryIds.GroupComments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(category.StoredState, Is.EqualTo(Contracts.MigrationStoredState.Blocked));
            Assert.That(category.HasError, Is.False);
            Assert.That(category.LastError, Is.Null);
        }
    }

    [Test]
    public void Optional_counts_sum_the_rows_and_carry_a_source_total_only_when_every_category_has_one()
    {
        var unresolved = Row(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.Complete) with { CopiedCount = 10, SourceTotal = 10 };
        var groupComments = Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete) with { SourceTotal = 0 };
        var eventLog = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete) with { CopiedCount = 100, SkippedCount = 5, AlreadyPresentCount = 1, SourceTotal = 106 };
        var archived = Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress) with { CopiedCount = 40, AlreadyPresentCount = 2 };

        var withoutEveryTotal = Build([unresolved, groupComments, eventLog, archived]).Optional;
        var withEveryTotal = Build([unresolved, groupComments, eventLog, archived with { SourceTotal = 900 }]).Optional;
        var withOneNotStarted = Build([groupComments, eventLog, archived with { SourceTotal = 900 }]).Optional;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((withoutEveryTotal.CopiedCount, withoutEveryTotal.SkippedCount, withoutEveryTotal.AlreadyPresentCount), Is.EqualTo((150L, 5L, 3L)));
            Assert.That(withoutEveryTotal.SourceTotal, Is.Null, "a percentage over a partial total would mislead");
            Assert.That(withEveryTotal.SourceTotal, Is.EqualTo(1016));
            Assert.That(withOneNotStarted.SourceTotal, Is.Null, "a category not started has no total yet");
        }
    }

    [Test]
    public void The_latest_date_is_served_at_whole_seconds()
    {
        var hostOpenedAt = StartedAt.AddTicks(1234567);

        var status = Build([Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress)], hostOpenedAt: hostOpenedAt);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Single(status, MigrationCategoryIds.EventLog).CopyRange!.Latest, Is.EqualTo(StartedAt), "a request is truncated to the second, so a latest date with ticks would refuse its own value");
            Assert.That(status.HostOpenedAt, Is.EqualTo(hostOpenedAt), "the marker itself keeps its ticks");
        }
    }

    [Test]
    public void The_latest_date_is_absent_before_a_host_opened()
    {
        var range = Single(Build([Row(MigrationCategoryIds.EventLog, MigrationCategoryState.NotStarted)], hostOpenedAt: null), MigrationCategoryIds.EventLog).CopyRange!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(range.Changeable, Is.True);
            Assert.That(range.Latest, Is.Null);
            Assert.That(range.Earliest, Is.EqualTo(new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc)));
        }
    }

    [Test]
    public void The_rate_is_the_rows_this_run_accounted_for_per_second_since_it_started_the_category()
    {
        var row = Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress) with { CopiedCount = 5000, SkippedCount = 30, AlreadyPresentCount = 20 };
        var running = new MigrationCopierSnapshot(MigrationCopierRunState.Running, row.CategoryId, Now.AddMinutes(-11), null, null, Now.AddSeconds(-200), 1050);

        var status = Build([Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete), row], copier: running);
        var rates = status.Categories.ToDictionary(category => category.CategoryId, category => category.RowsPerSecond);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rates[row.CategoryId], Is.EqualTo(20.0), "4000 rows in 200 seconds, leaving out the 1050 earlier runs accounted for");
            Assert.That(rates[MigrationCategoryIds.EventLog], Is.Null, "only the category the copier is on has a rate");
        }
    }

    [Test]
    public void The_rate_is_absent_until_a_batch_of_this_run_commits()
    {
        var row = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress) with { CopiedCount = 1050 };
        var running = new MigrationCopierSnapshot(MigrationCopierRunState.Running, row.CategoryId, Now.AddMinutes(-1), null, null, Now.AddSeconds(-30), 1050);

        Assert.That(Single(Build([row], copier: running), row.CategoryId).RowsPerSecond, Is.Null, "zero rows a second would read as a copy that never ends");
    }

    [Test]
    public void The_rate_is_absent_unless_the_copier_is_running()
    {
        var row = Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress) with { CopiedCount = 5000 };
        var copier = new MigrationCopierSnapshot(MigrationCopierRunState.Stopping, row.CategoryId, Now.AddMinutes(-11), null, null, Now.AddSeconds(-200), 1000);

        Assert.That(Single(Build([row], copier: copier), row.CategoryId).RowsPerSecond, Is.Null);
    }

    static Contracts.MigrationStatus Build(
        IReadOnlyList<MigrationCheckpoint> rows,
        DateTime? hostOpenedAt = null,
        MigrationCopierSnapshot? copier = null) =>
        MigrationStatusProjection.Build(rows, hostOpenedAt, cancelRequestedAt: null, copier ?? Idle, EveryCategory, Retention, Now, includeErrors: true);

    static Contracts.MigrationCategoryStatus Single(Contracts.MigrationStatus status, string categoryId) =>
        status.Categories.Single(category => category.CategoryId == categoryId);

    static MigrationCheckpoint Row(string categoryId, MigrationCategoryState state) =>
        new(categoryId, state, null, 0, 0, null, null, null, null, null, null);
}
