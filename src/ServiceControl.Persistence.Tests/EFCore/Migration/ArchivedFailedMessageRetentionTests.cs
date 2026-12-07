namespace ServiceControl.Persistence.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ServiceControl.MessageFailures;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.DataMigration;

class ArchivedFailedMessageRetentionTests : ErrorIngestionTestBase
{
    [SetUp]
    public Task OpenTarget() => Target.Open();

    IMigrationTarget Target => ServiceProvider.GetRequiredService<IMigrationTarget>();

    static readonly MigrationCategory ArchivedCategory = MigrationCategoryRegistry.Find(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

    static readonly MigrationCategory RequiredCategory = MigrationCategoryRegistry.Find(MigrationCategoryIds.RecentAndRetriedFailedMessages);

    [Test]
    public async Task A_message_past_the_sweepers_cutoff_is_skipped_and_a_kept_one_survives_the_sweep()
    {
        var cutoff = Now - EFSettings.ErrorRetentionPeriod;
        var expired = new IngestedFailure();
        var kept = new IngestedFailure();
        var sweptByTheSweeper = new IngestedFailure();
        var body = OverTheCap();

        var result = await Target.Write(
            ArchivedCategory,
            new MigrationBatch([ArchivedRow(expired, cutoff.AddMinutes(-1), body), ArchivedRow(kept, cutoff.AddMinutes(1), body)], "FailedMessages/last"),
            Checkpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages));

        await Store(((FailedMessageDocumentTranslation.Translated)FailedMessageDocumentTranslator.Translate(ArchivedRow(sweptByTheSweeper, cutoff.AddMinutes(-1), body))).Row);
        await SetCheckpoint(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Complete);
        await RunRetentionSweep();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Copied, Is.EqualTo(1));
            Assert.That(result.SkippedRows, Is.EqualTo(new[] { new MigrationSkippedRow($"FailedMessages/{expired.UniqueMessageIdString}", MigrationSkipReason.PastRetention) }));
            Assert.That(RecordedBodies.Written.Select(stored => stored.BodyId), Is.EqualTo(new[] { kept.UniqueMessageId.ToString() }), "a body written for a skipped row is never read and never swept");
            Assert.That(await FindFailedMessage(sweptByTheSweeper.UniqueMessageId), Is.Null, "the sweep deleted nothing, so the kept row surviving proves nothing");
            Assert.That(await FindFailedMessage(kept.UniqueMessageId), Is.Not.Null, "the sweep deleted a row the copy kept, so the copy and the sweep use different cutoffs");
        }
    }

    [Test]
    public async Task The_required_copy_keeps_an_archived_message_past_the_cutoff_with_its_retry_claim()
    {
        var expired = new IngestedFailure();

        var result = await Target.Write(
            RequiredCategory,
            new MigrationBatch([ArchivedRow(expired, Now - EFSettings.ErrorRetentionPeriod - TimeSpan.FromDays(1), OverTheCap(), claimHeld: true)], "FailedMessages/last"),
            Checkpoint(MigrationCategoryIds.RecentAndRetriedFailedMessages));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result.Copied, result.Skipped), Is.EqualTo((1, 0)), "skipping it here would drop the retry claim it holds");
            Assert.That(await CountRetryRows(expired.UniqueMessageId), Is.EqualTo(1));
        }
    }

    MigrationBody OverTheCap() => new(Encoding.UTF8.GetBytes(new string('a', EFSettings.BodyStorage.MaxBodySizeToStore * 2)), "text/plain");

    static MigrationRow ArchivedRow(IngestedFailure failure, DateTime statusChangedAt, MigrationBody body, bool claimHeld = false) =>
        new($"FailedMessages/{failure.UniqueMessageIdString}", failure.ToFailedMessage(FailedMessageStatus.Archived), new Dictionary<string, object>
        {
            [MigrationMetadataKeys.StatusChangedAt] = statusChangedAt,
            [MigrationMetadataKeys.LastModified] = statusChangedAt,
            [MigrationMetadataKeys.RetryClaimHeld] = claimHeld
        }, body);

    static MigrationCheckpoint Checkpoint(string categoryId) =>
        new(categoryId, MigrationCategoryState.InProgress, null, 0, 0, null, null, null, null, null, null);
}
