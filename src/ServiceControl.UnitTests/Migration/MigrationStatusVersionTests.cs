#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using ServiceControl.Infrastructure;
using ServiceControl.Migration;
using ServiceControl.Migration.Api;
using ServiceControl.Persistence.DataMigration;
using Contracts = ServiceControl.Api.Contracts;

[TestFixture]
class MigrationStatusVersionTests
{
    static readonly DateTime At = new(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc);

    static TimeSpan? Retention(string categoryId) => MigrationCopiesFromRules.RetentionFor(categoryId, TimeSpan.FromDays(14), TimeSpan.FromDays(10));

    // The running category comes last, so a move can replace it with Rows[^1].
    static readonly Inputs Baseline = new(
        [
            Row(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete, 3),
            Row(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.Complete, 40),
            Row(MigrationCategoryIds.GroupComments, MigrationCategoryState.Complete, 5),
            Row(MigrationCategoryIds.EventLog, MigrationCategoryState.Complete, 61),
            Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.InProgress, 14)
        ],
        At,
        null,
        new MigrationCopierSnapshot(MigrationCopierRunState.Running, MigrationCategoryIds.ArchivedAndResolvedFailedMessages, At.AddMinutes(1), null, null),
        [MigrationCategoryIds.KnownEndpoints, MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryIds.GroupComments, MigrationCategoryIds.EventLog, MigrationCategoryIds.ArchivedAndResolvedFailedMessages],
        ErrorsVisible: true,
        Now: At.AddHours(2),
        RetentionFor: Retention);

    static IEnumerable<TestCaseData> Moves()
    {
        yield return Move("cancel_requested_at", inputs => inputs with { CancelRequestedAt = At.AddHours(1) });
        yield return Move("host_opened_at", inputs => inputs with { HostOpenedAt = At.AddMinutes(1) });
        yield return Move("run_state", inputs => inputs with { Copier = inputs.Copier with { RunState = MigrationCopierRunState.Stopping } });
        yield return Move("current_category_id", inputs => inputs with { Copier = inputs.Copier with { CurrentCategoryId = MigrationCategoryIds.EventLog } });
        yield return Move("started_at", inputs => inputs with { Copier = inputs.Copier with { StartedAt = At.AddMinutes(2) } });
        yield return Move("stopped_at", inputs => inputs with { Copier = inputs.Copier with { StoppedAt = At.AddMinutes(3) } });
        yield return Move("last_error", inputs => inputs with { Copier = inputs.Copier with { LastError = "The RavenDB migration source could not be opened" } });
        yield return Move("phase", inputs => inputs with { Copyable = [] });
        yield return Move("a row's version", inputs => inputs with { Rows = [.. inputs.Rows[..^1], inputs.Rows[^1] with { Version = 15 }] });
        yield return Move("a row's stored state at the same version", inputs => inputs with { Rows = [.. inputs.Rows[..^1], inputs.Rows[^1] with { State = MigrationCategoryState.Paused }] });
        yield return Move("a row added", inputs => inputs with { Rows = [.. inputs.Rows, Row(MigrationCategoryIds.EndpointSettings, MigrationCategoryState.Complete, 2)] });
        yield return Move("the earliest date, once the clock passes UTC midnight", inputs => inputs with { Now = At.Date.AddDays(1).AddSeconds(1) });
        yield return Move("rows_per_second", inputs => inputs with
        {
            Rows = [.. inputs.Rows[..^1], inputs.Rows[^1] with { CopiedCount = 3000 }],
            Copier = inputs.Copier with { CategoryStartedAt = inputs.Now.AddSeconds(-100), ProcessedAtCategoryStart = 1000 }
        });
    }

    [TestCaseSource(nameof(Moves))]
    public void The_tag_moves_with_each_term(Func<Inputs, Inputs> move)
    {
        Assert.That(Tag(move(Baseline)), Is.Not.EqualTo(Tag(Baseline)));
    }

    [Test]
    public void A_reader_and_a_manager_never_share_a_tag()
    {
        Assert.That(Tag(Baseline with { ErrorsVisible = false }), Is.Not.EqualTo(Tag(Baseline)),
            "the two bodies differ once an error exists, so a cache keyed on the tag must tell them apart from the start");
    }

    [Test]
    public void The_order_the_rows_arrive_in_does_not_change_the_tag()
    {
        Assert.That(Tag(Baseline with { Rows = [.. Baseline.Rows.Reverse()] }), Is.EqualTo(Tag(Baseline)));
    }

    [Test]
    public void The_tag_holds_within_a_utc_day()
    {
        Assert.That(Tag(Baseline with { Now = At.Date.AddHours(23).AddMinutes(59) }), Is.EqualTo(Tag(Baseline with { Now = At.Date.AddMinutes(1) })),
            "the earliest date is the start of a UTC day, so a poll that changes nothing else gets a 304 all day");
    }

    [Test]
    public void A_finished_copy_keeps_its_tag_across_midnight()
    {
        var finished = Baseline with { Rows = [.. Baseline.Rows[..^1], Baseline.Rows[^1] with { State = MigrationCategoryState.Complete }] };

        Assert.That(Tag(finished with { Now = At.Date.AddDays(3) }), Is.EqualTo(Tag(finished)),
            "a finished copy serves no earliest date, so its tag does not follow the clock");
    }

    [Test]
    public void A_rate_that_moves_by_less_than_a_tenth_keeps_the_tag()
    {
        var running = Baseline with
        {
            Rows = [.. Baseline.Rows[..^1], Baseline.Rows[^1] with { CopiedCount = 3000 }],
            Copier = Baseline.Copier with { CategoryStartedAt = Baseline.Now.AddSeconds(-100), ProcessedAtCategoryStart = 1000 }
        };

        Assert.That(Tag(running with { Rows = [.. running.Rows[..^1], running.Rows[^1] with { CopiedCount = 3001 }] }), Is.EqualTo(Tag(running)),
            "the rate is a term at one decimal, so a poll between batches is not a new body to every cache");
    }

    static TestCaseData Move(string term, Func<Inputs, Inputs> move) => new TestCaseData(move).SetArgDisplayNames(term);

    static Contracts.MigrationStatus Build(Inputs inputs) =>
        MigrationStatusProjection.Build(inputs.Rows, inputs.HostOpenedAt, inputs.CancelRequestedAt, inputs.Copier, inputs.Copyable, inputs.RetentionFor, inputs.Now, inputs.ErrorsVisible);

    static DataVersion Tag(Inputs inputs) => MigrationStatusVersion.Of(Build(inputs), inputs.ErrorsVisible);

    static MigrationCheckpoint Row(string categoryId, MigrationCategoryState state, long version) =>
        new(categoryId, state, null, 0, 0, null, null, null, null, null, null, Version: version);

    public sealed record Inputs(
        MigrationCheckpoint[] Rows,
        DateTime? HostOpenedAt,
        DateTime? CancelRequestedAt,
        MigrationCopierSnapshot Copier,
        string[] Copyable,
        bool ErrorsVisible,
        DateTime Now,
        Func<string, TimeSpan?> RetentionFor);
}
