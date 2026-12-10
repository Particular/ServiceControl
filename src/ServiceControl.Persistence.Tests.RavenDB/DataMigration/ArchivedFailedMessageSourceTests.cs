namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.MessageFailures;
using ServiceControl.MessageFailures.Api;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class ArchivedFailedMessageSourceTests : RavenMigrationSourceTestBase
{
    static readonly DateTime WindowStart = new(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);

    static readonly MigrationCategory Registered = MigrationCategoryRegistry.Find(MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

    [Test]
    public async Task Reads_archived_and_resolved_messages_and_neither_of_the_other_two_statuses()
    {
        var archived = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        var resolved = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Resolved));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.RetryIssued));
        await CompleteDatabaseOperation();

        await using var source = await OpenMigrationSource();

        var rows = (await CollectBatches(source, Registered)).SelectMany(batch => batch.Rows).ToList();

        Assert.That(rows.Select(row => ((FailedMessage)row.Document).UniqueMessageId),
            Is.EquivalentTo(new[] { archived.UniqueMessageId, resolved.UniqueMessageId }),
            "the unresolved and retry-issued messages belong to other categories and must not be read twice");
    }

    [Test]
    public async Task Resolves_status_changed_at_and_expiry_from_the_expiry_stamp()
    {
        var expires = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        var message = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        await StampExpiry(message.Id, expires);
        await CompleteDatabaseOperation();

        await using var source = await OpenMigrationSource();

        var rows = (await CollectBatches(source, Registered)).SelectMany(batch => batch.Rows).ToList();

        var sourceRetention = ((RavenPersisterSettings)PersistenceSettings).ErrorRetentionPeriod;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows.Single().Metadata[MigrationMetadataKeys.StatusChangedAt], Is.EqualTo(expires - sourceRetention),
                "the target is handed the time the status changed, never the expiry stamp or the retention period it came from");
            Assert.That(rows.Single().Metadata[MigrationMetadataKeys.ExpiresAt], Is.EqualTo(expires),
                "the status change plus the retention period the stamp was set with is the stamp itself");
        }
    }

    [Test]
    public async Task Says_which_messages_have_no_expiry_so_their_status_time_is_their_last_attempt()
    {
        var unstamped = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived));
        var stamped = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Resolved));
        await StampExpiry(stamped.Id, new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc));
        await CompleteDatabaseOperation();

        var rows = await ReadRegistered();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows[unstamped.Id].Metadata[MigrationMetadataKeys.StatusChangedAtFromLastAttempt], Is.True, "only the source knows the time came from the last attempt, so the target cannot warn without this");
            Assert.That(rows[stamped.Id].Metadata.ContainsKey(MigrationMetadataKeys.StatusChangedAtFromLastAttempt), Is.False);
        }
    }

    [Test]
    public async Task Counts_every_archived_and_resolved_message_and_reads_and_estimates_only_those_from_copies_from()
    {
        var expected = await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();
        var read = (await CollectBatches(source, Registered, WindowStart)).SelectMany(batch => batch.Rows).Select(row => row.SourceId).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await source.Count(Registered), Is.EqualTo(4), "the unresolved message is not this category's");
            Assert.That(read, Is.EquivalentTo(expected), "a message last modified on the date is in range, and the unresolved one inside it is not this category's");
            Assert.That(await source.EstimateCount(Registered, WindowStart), Is.EqualTo(read.Length), "a total the copy never reaches leaves progress short of 100%, and one it passes goes over");
        }
    }

    [Test]
    public async Task Resumes_past_a_cursor_whose_message_has_been_deleted()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();
        var ids = (await CollectBatches(source, Registered)).SelectMany(batch => batch.Rows).Select(row => row.SourceId).ToArray();
        var cursor = (await CollectBatches(source, Registered, batchSize: 2)).First().Cursor;

        using (var session = DocumentStore.OpenAsyncSession())
        {
            session.Delete(MigrationDateCursor.Parse(cursor).SourceId);
            await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
        }

        await CompleteDatabaseOperation();

        var resumed = (await CollectBatches(source, Registered, resumeAfter: cursor)).SelectMany(batch => batch.Rows).Select(row => row.SourceId);

        Assert.That(resumed, Is.EqualTo(ids.Skip(2)), "RavenDB expires archived and resolved messages, so a copy paused long enough loses its cursor message, and stopping would strand it");
    }

    // An unresolved message inside the window is there to show the window narrows the statuses rather than adding to them.
    async Task<string[]> SeedEitherSideOfTheWindow()
    {
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived), WindowStart.AddTicks(-1));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Resolved), WindowStart.AddDays(-30));
        var onTheEdge = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Archived), WindowStart);
        var inside = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Resolved), WindowStart.AddDays(1));
        await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Unresolved), WindowStart.AddDays(1));
        await CompleteDatabaseOperation();

        return [onTheEdge.Id, inside.Id];
    }

    async Task<Dictionary<string, MigrationRow>> ReadRegistered()
    {
        await using var source = await OpenMigrationSource();

        return (await CollectBatches(source, Registered)).SelectMany(batch => batch.Rows).ToDictionary(row => row.SourceId);
    }

    async Task StampExpiry(string documentId, DateTime expires)
    {
        using var session = await SessionProvider.OpenSession();
        var document = await session.LoadAsync<FailedMessage>(documentId);
        session.Advanced.GetMetadataFor(document)[Raven.Client.Constants.Documents.Metadata.Expires] = expires;
        await session.SaveChangesAsync();
    }
}
