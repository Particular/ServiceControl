namespace ServiceControl.Migration.AcceptanceTests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using ServiceControl.MessageFailures;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.EFCore.Entities;
using ServiceControl.Persistence.Tests;

[TestFixture]
[NonParallelizable]
class ArchivedFailedMessageMigrationTests : MigrationAcceptanceTest
{
    const string CategoryId = MigrationCategoryIds.ArchivedAndResolvedFailedMessages;

    // The product stamps an expiry on every archived message. Without one the source falls back to the attempt time,
    // which IngestedFailure sets months back, so the message would already be past retention.
    static readonly DateTime NotYetExpired = DateTime.UtcNow.Date.AddDays(30);

    [Test]
    public async Task Copies_an_archived_message_with_its_body_and_reads_it_back_through_both_persisters_own_APIs()
    {
        var failure = new IngestedFailure();
        await SeedArchived(failure, NotYetExpired);

        using var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase);
        var fromSource = await session.LoadAsync<FailedMessage>($"FailedMessages/{failure.UniqueMessageIdString}");

        var result = await CopyCategory(CategoryId);

        var row = await GetFailedMessage(failure.UniqueMessageId);
        var fromTarget = await FailedMessageQueryStore.GetFailedMessage(failure.UniqueMessageIdString);

        Assert.That(result.Copied, Is.EqualTo(1));
        Assert.That(fromTarget, Is.Not.Null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.Status, Is.EqualTo(FailedMessageStatus.Archived));
            Assert.That(row.BodyText, Is.EqualTo("<order>1</order>"));
            Assert.That(fromTarget.UniqueMessageId, Is.EqualTo(fromSource.UniqueMessageId));
            Assert.That(fromTarget.Status, Is.EqualTo(FailedMessageStatus.Archived));
            Assert.That(fromTarget.ProcessingAttempts[^1].MessageId, Is.EqualTo(fromSource.ProcessingAttempts[^1].MessageId));
        }
    }

    [Test]
    public async Task A_copied_archived_message_keeps_the_status_change_its_expiry_stamp_records()
    {
        var failure = new IngestedFailure();

        // In the future, so the source database's own expiration cannot delete the document first.
        var expires = DateTime.UtcNow.Date.AddDays(20);
        await SeedArchived(failure, expires);

        // The target was built in SetUp with ten days, and the source is opened by the copy, so only the source reads this.
        var sourceRetention = TimeSpan.FromDays(7);
        SetSourceVariable("SERVICECONTROL_ERRORRETENTIONPERIOD", sourceRetention.ToString());
        Assert.That(EFSettings.ErrorRetentionPeriod, Is.Not.EqualTo(sourceRetention), "the test cannot tell which retention period was used unless the two differ");

        await CopyCategory(CategoryId);

        Assert.That((await GetFailedMessage(failure.UniqueMessageId)).StatusChangedAt, Is.EqualTo(expires - sourceRetention),
            "the expiry stamp was set with the source's retention period, so only that period gives back the time the status changed");
    }

    [Test]
    public async Task A_message_the_customer_un_archived_after_cutover_keeps_the_status_they_gave_it()
    {
        var failure = new IngestedFailure();
        await SeedArchived(failure, NotYetExpired);

        await QueryTarget(async db =>
        {
            db.FailedMessages.Add(new FailedMessageEntity
            {
                UniqueMessageId = failure.UniqueMessageId,
                Status = FailedMessageStatus.Unresolved,
                HeadersJson = "{}",
                FailingEndpointAddress = "error"
            });

            return await db.SaveChangesAsync();
        });

        var result = await CopyCategory(CategoryId);

        var row = await GetFailedMessage(failure.UniqueMessageId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.Status, Is.EqualTo(FailedMessageStatus.Unresolved), "the live system's version is newer than the source's");
            Assert.That(result.AlreadyPresent, Is.EqualTo(1));
            Assert.That(result.Copied, Is.Zero);
            Assert.That(result.Skipped, Is.Zero, "a row the live system already holds is not a loss");
        }
    }

    [Test]
    public async Task An_expired_archived_message_with_no_body_is_skipped_as_past_retention_and_the_category_is_done()
    {
        var failure = new IngestedFailure();

        // No @expires and no attachment, so the source dates it from its attempt, which is months past the source's retention.
        await SeedSource(($"FailedMessages/{failure.UniqueMessageIdString}", failure.ToFailedMessage(FailedMessageStatus.Archived)));
        await SeedCheckpoint(new MigrationCheckpoint(CategoryId, MigrationCategoryState.NotStarted, null, 0, 0, null, null, null, null, null, null)
        {
            StartedWindowSeconds = (long)TimeSpan.FromDays(1).TotalSeconds
        });

        var result = await CopyCategory(CategoryId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Saved.State, Is.EqualTo(MigrationCategoryState.Complete), "a body read that finds nothing skips the row as BodyMissing, which leaves the category Failed over a message the sweeper deletes anyway");
            Assert.That(result.Saved.SkipReasons, Is.EquivalentTo(new Dictionary<MigrationSkipReason, long> { [MigrationSkipReason.PastRetention] = 1 }));
            Assert.That((result.Copied, result.Skipped), Is.EqualTo((0, 1)));
            Assert.That(await FindFailedMessage(failure.UniqueMessageId), Is.Null);
        }
    }

    [Test]
    public async Task The_two_categories_cursors_are_independent_even_though_they_read_the_same_collection()
    {
        // The acceptance source databases have no indexes, so these runs take the walk path. The RavenDB source tests cover the index paths.
        // Both categories scan the whole collection in id order, so ids in two waves make their cursors differ.
        var failures = Enumerable.Range(0, 4).Select(_ => new IngestedFailure()).OrderBy(failure => failure.UniqueMessageIdString, StringComparer.Ordinal).ToArray();
        var (firstArchived, firstUnresolved, secondUnresolved, secondArchived) = (failures[0], failures[1], failures[2], failures[3]);
        await SeedArchiveWindow();

        await SeedSourceWithBody(firstUnresolved.ToFailedMessage(), firstUnresolved.Body, firstUnresolved.ContentType);
        await SeedArchived(firstArchived, NotYetExpired);
        var firstUnresolvedCopy = await CopyCategory(MigrationCategoryIds.UnresolvedFailedMessages);
        var unresolvedCursor = (await ReadCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages)).Cursor;

        await SeedSourceWithBody(secondUnresolved.ToFailedMessage(), secondUnresolved.Body, secondUnresolved.ContentType);
        await SeedArchived(secondArchived, NotYetExpired);
        var archivedCopy = await CopyCategory(CategoryId);
        var archivedCursor = (await ReadCheckpoint(CategoryId)).Cursor;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstUnresolvedCopy.Copied, Is.EqualTo(1));
            Assert.That(archivedCopy.Copied, Is.EqualTo(2), "the archive copy starts from the start of the collection, not from the unresolved cursor");
            Assert.That(archivedCursor, Is.Not.EqualTo(unresolvedCursor));
            Assert.That((await ReadCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages)).Cursor, Is.EqualTo(unresolvedCursor), "the archive copy moved the unresolved cursor");
        }

        var finished = await ReadCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages);
        await CheckpointStore.Upsert(finished with { State = MigrationCategoryState.InProgress, SettledAt = null });

        var resumed = await CopyCategory(MigrationCategoryIds.UnresolvedFailedMessages);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.Copied, Is.EqualTo(1), "the unresolved copy did not resume after its own cursor and copy only the later unresolved message");
            Assert.That(resumed.AlreadyPresent, Is.Zero, "the unresolved copy read a row again, so it did not resume after its own cursor");
        }
    }

    [Test]
    public async Task Copies_five_thousand_archived_messages_across_many_batches()
    {
        var failures = Enumerable.Range(0, 5000).Select(_ => new IngestedFailure()).ToArray();
        await SeedSourceWithBodies([.. failures.Select(failure => (failure.ToFailedMessage(FailedMessageStatus.Archived), failure.Body, failure.ContentType))]);
        await StampExpiry(failures, NotYetExpired);
        await SeedArchiveWindow();
        var batchSize = await Target.BatchSizeFor(MigrationCategoryRegistry.Find(CategoryId)!);
        Assert.That(failures.Length, Is.GreaterThan(batchSize), "the test needs more rows than one statement takes");

        var result = await CopyCategory(CategoryId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Copied, Is.EqualTo(failures.Length));
            Assert.That(await QueryTarget(db => db.FailedMessages.CountAsync()), Is.EqualTo(failures.Length));
        }
    }

    Task SeedArchiveWindow() =>
        SeedCheckpoint(new MigrationCheckpoint(CategoryId, MigrationCategoryState.NotStarted, null, 0, 0, null, null, null, null, null, null)
        {
            StartedWindowSeconds = (long)TimeSpan.FromDays(1).TotalSeconds
        });

    async Task StampExpiry(IngestedFailure[] failures, DateTime expires)
    {
        using var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase);
        var documents = await session.LoadAsync<FailedMessage>(failures.Select(failure => $"FailedMessages/{failure.UniqueMessageIdString}"));
        foreach (var document in documents.Values)
        {
            session.Advanced.GetMetadataFor(document)[Raven.Client.Constants.Documents.Metadata.Expires] = expires;
        }

        await session.SaveChangesAsync();
    }

    // The stamp goes on after the body, because SeedSourceWithBody stores no metadata.
    async Task SeedArchived(IngestedFailure failure, DateTime expires)
    {
        await SeedSourceWithBody(failure.ToFailedMessage(FailedMessageStatus.Archived), failure.Body, failure.ContentType);

        using var session = SourceStore.OpenAsyncSession(Source.PrimaryDatabase);
        var document = await session.LoadAsync<FailedMessage>($"FailedMessages/{failure.UniqueMessageIdString}");
        session.Advanced.GetMetadataFor(document)[Raven.Client.Constants.Documents.Metadata.Expires] = expires;
        await session.SaveChangesAsync();
    }
}
