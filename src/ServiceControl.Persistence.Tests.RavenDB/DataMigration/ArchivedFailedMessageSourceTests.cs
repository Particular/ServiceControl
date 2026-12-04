namespace ServiceControl.Persistence.Tests.RavenDB.DataMigration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Raven.Client.Documents.Operations.Indexes;
using ServiceControl.Configuration;
using ServiceControl.MessageFailures;
using ServiceControl.MessageFailures.Api;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.Persistence.RavenDB.DataMigration;
using ServiceControl.Persistence.RavenDB.DataMigration.Readers;
using ServiceControl.Persistence.Recoverability.Editing;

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
    public async Task Says_which_resolved_messages_RavenDB_holds_an_edit_lock_for()
    {
        var locked = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Resolved));
        var unlocked = await SeedFailedMessage(new IngestedFailure().ToFailedMessage(FailedMessageStatus.Resolved));

        using (var session = DocumentStore.OpenAsyncSession())
        {
            var editId = FailedMessageEdit.MakeDocumentId(locked.UniqueMessageId);
            await session.StoreAsync(new FailedMessageEdit { Id = editId, FailedMessageId = locked.Id, EditId = "edit-1" }, editId);
            await session.SaveChangesAsync();
        }

        await CompleteDatabaseOperation();

        var rows = await ReadRegistered();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows[locked.Id].Metadata[MigrationMetadataKeys.EditLockNotCopied], Is.True, "the lock is not copied, so without this nobody is told the message can be edited once more");
            Assert.That(rows[unlocked.Id].Metadata.ContainsKey(MigrationMetadataKeys.EditLockNotCopied), Is.False);
        }
    }

    [Test]
    public async Task The_window_count_equals_the_rows_the_windowed_read_returns([Values] bool indexDisabled)
    {
        var expected = await SeedEitherSideOfTheWindow();

        if (indexDisabled)
        {
            await DocumentStore.Maintenance.SendAsync(new DisableIndexOperation(new FailedMessageViewIndex().IndexName), TestContext.CurrentContext.CancellationToken);
        }

        await using var lifecycle = await OpenLifecycle();
        await using var source = await OpenMigrationSource();
        var queries = 0;
        lifecycle.DocumentStore.GetRequestExecutor(((RavenPersisterSettings)PersistenceSettings).DatabaseName).OnBeforeRequest += (_, request) =>
        {
            if (new Uri(request.Url).AbsolutePath.EndsWith("/queries", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref queries);
            }
        };

        var count = await new ArchivedAndResolvedFailedMessagesReader(lifecycle, new CapturingLogger()).Count(WindowStart, TestContext.CurrentContext.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.CurrentContext.CancellationToken);
        var read = (await CollectBatches(source, Registered, WindowStart)).SelectMany(batch => batch.Rows).Select(row => row.SourceId).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(read.Length), "a total the copy never reaches leaves progress short of 100%, and one it passes goes over");
            Assert.That(read, Is.EquivalentTo(expected), "the count and the read have to agree on the window and the statuses, not just on each other");
            Assert.That(queries, indexDisabled ? Is.Zero : Is.GreaterThanOrEqualTo(2), indexDisabled
                ? "a disabled index cannot be trusted, so the count walks the documents and queries nothing"
                : "the trust check queries the index once and a trusted count queries it once more, while a walk after a passing trust check gives 1");
        }
    }

    [Test]
    public async Task The_source_counts_every_archived_and_resolved_message_with_no_window_and_only_the_window_with_one()
    {
        await SeedEitherSideOfTheWindow();

        await using var source = await OpenMigrationSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await source.Count(Registered, null), Is.EqualTo(4), "a row with no saved window counts everything it copies, and the unresolved message is not this category's");
            Assert.That(await source.Count(Registered, WindowStart), Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Resumes_after_a_cursor_whose_message_has_been_deleted([Values] bool indexDisabled)
    {
        await SeedEitherSideOfTheWindow();

        if (indexDisabled)
        {
            await DocumentStore.Maintenance.SendAsync(new DisableIndexOperation(new FailedMessageViewIndex().IndexName), TestContext.CurrentContext.CancellationToken);
        }

        await using var source = await OpenMigrationSource();
        var ids = (await CollectBatches(source, Registered)).SelectMany(batch => batch.Rows).Select(row => row.SourceId).ToArray();
        var cursor = (await CollectBatches(source, Registered, batchSize: 2)).First().Cursor;

        using (var session = DocumentStore.OpenAsyncSession())
        {
            session.Delete(cursor);
            await session.SaveChangesAsync(TestContext.CurrentContext.CancellationToken);
        }

        var logger = new CapturingLogger();
        await using var lifecycle = await OpenLifecycle();
        var resumed = new List<string>();

        await foreach (var batch in new ArchivedAndResolvedFailedMessagesReader(lifecycle, logger).Read(cursor, 100, TestContext.CurrentContext.CancellationToken))
        {
            resumed.AddRange(batch.Rows.Select(row => row.SourceId));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed, Is.EqualTo(ids.Skip(2)), "RavenDB expires archived and resolved messages and a row read twice counts as present, so refusing would strand an interrupted copy");
            Assert.That(logger.Warnings, Has.Exactly(1).Contains(MigrationCategoryIds.ArchivedAndResolvedFailedMessages).And.Contains(cursor), "the warning is the only trace that the copy carried on past a missing message");
            Assert.That(logger.Warnings, Has.Count.EqualTo(1));
        }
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

    async Task<RavenReadOnlySourceLifecycle> OpenLifecycle()
    {
        var lifecycle = new RavenReadOnlySourceLifecycle((RavenPersisterSettings)PersistenceSettings, new SettingsRootNamespace("ServiceControl"));
        await lifecycle.Open(TestContext.CurrentContext.CancellationToken);
        return lifecycle;
    }

    async Task StampExpiry(string documentId, DateTime expires)
    {
        using var session = await SessionProvider.OpenSession();
        var document = await session.LoadAsync<FailedMessage>(documentId);
        session.Advanced.GetMetadataFor(document)[Raven.Client.Constants.Documents.Metadata.Expires] = expires;
        await session.SaveChangesAsync();
    }

    sealed class CapturingLogger : ILogger<ArchivedAndResolvedFailedMessagesReader>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
