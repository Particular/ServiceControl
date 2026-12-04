namespace ServiceControl.Persistence.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using ServiceControl.MessageFailures;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.Abstractions;

class ArchivedFailedMessageChangeLogTests : PersistenceTestBase
{
    readonly TargetWarnings targetWarnings = new();

    public ArchivedFailedMessageChangeLogTests() => RegisterServices = services => services.AddSingleton<ILoggerProvider>(targetWarnings);

    [SetUp]
    public Task OpenTarget() => Target.Open();

    IMigrationTarget Target => ServiceProvider.GetRequiredService<IMigrationTarget>();

    static readonly MigrationCategory ArchivedCategory = MigrationCategoryRegistry.Find(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

    [Test]
    public async Task Each_copied_message_whose_status_time_or_edit_lock_changes_gets_one_line_naming_it()
    {
        var retention = ((EFPersisterSettings)PersistenceSettings).ErrorRetentionPeriod;
        var substituted = new IngestedFailure();
        var afterNow = new IngestedFailure();
        var beforeLastAttempt = new IngestedFailure();
        var locked = new IngestedFailure();
        var clean = new IngestedFailure();
        var skippedAsExpired = new IngestedFailure();

        var batch = new MigrationBatch(
        [
            Row(substituted, FailedMessageStatus.Archived, substituted.AttemptedAt, MigrationMetadataKeys.StatusChangedAtFromLastAttempt),
            Row(afterNow, FailedMessageStatus.Resolved, Now.AddDays(1)),
            Row(beforeLastAttempt, FailedMessageStatus.Archived, beforeLastAttempt.AttemptedAt.AddDays(-1)),
            Row(locked, FailedMessageStatus.Resolved, locked.AttemptedAt.AddDays(1), MigrationMetadataKeys.EditLockNotCopied),
            Row(clean, FailedMessageStatus.Archived, clean.AttemptedAt.AddDays(1)),
            Row(skippedAsExpired, FailedMessageStatus.Archived, Now - retention - TimeSpan.FromDays(1), MigrationMetadataKeys.StatusChangedAtFromLastAttempt)
        ], "FailedMessages/last");

        var result = await Target.Write(ArchivedCategory, batch, new MigrationCheckpoint(ArchivedCategory.Id, MigrationCategoryState.InProgress, null, 0, 0, null, null, null, null, null, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result.Copied, result.Skipped, result.Changed), Is.EqualTo((5, 1, 4)));
            Assert.That(targetWarnings.Messages.Where(line => line.StartsWith("Changed ")), Is.EquivalentTo(new[]
            {
                Line(substituted, $"It is Archived with no RavenDB expiry, so the copy took {substituted.AttemptedAt:O}, its last attempt, as the time its status changed. SQL will expire it counting from then."),
                Line(afterNow, $"Its RavenDB expiry minus ServiceControl/ErrorRetentionPeriod gives {Now.AddDays(1):O}, which is after now, so the retention period has changed since RavenDB set it. SQL stores that as the time its status changed, and still expires it when RavenDB would have."),
                Line(beforeLastAttempt, $"Its RavenDB expiry minus ServiceControl/ErrorRetentionPeriod gives {beforeLastAttempt.AttemptedAt.AddDays(-1):O}, which is before its last attempt, so the retention period has changed since RavenDB set it. SQL stores that as the time its status changed, and still expires it when RavenDB would have."),
                Line(locked, "RavenDB holds an edit lock for it, which is not copied. After the move it can be edited once more.")
            }), "a clean message and one skipped as past retention change nothing in SQL, so neither gets a line");
        }
    }

    static string Line(IngestedFailure failure, string detail) =>
        $"Changed FailedMessages/{failure.UniqueMessageIdString} in category {MigrationCategoryIds.ArchivedAndResolvedFailedMessages} on the way into SQL: {detail}";

    static MigrationRow Row(IngestedFailure failure, FailedMessageStatus status, DateTime statusChangedAt, params string[] trueKeys)
    {
        var metadata = new Dictionary<string, object>
        {
            [MigrationMetadataKeys.StatusChangedAt] = statusChangedAt,
            [MigrationMetadataKeys.LastModified] = statusChangedAt
        };

        foreach (var key in trueKeys)
        {
            metadata[key] = true;
        }

        return new($"FailedMessages/{failure.UniqueMessageIdString}", failure.ToFailedMessage(status), metadata, new MigrationBody(Encoding.UTF8.GetBytes("<order>1</order>"), "text/xml"));
    }
}
