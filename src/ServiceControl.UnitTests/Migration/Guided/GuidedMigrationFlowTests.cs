namespace ServiceControl.UnitTests.Migration.Guided;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Hosting.Commands;
using ServiceControl.Migration.Guided;
using ServiceControl.Persistence;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class GuidedMigrationFlowTests
{
    [Test]
    public async Task A_first_run_numbers_only_the_steps_that_ran()
    {
        var harness = new GuidedMigrationHarness();
        harness.Source.Seed(MigrationCategoryIds.KnownEndpoints, GuidedMigrationHarness.Row("KnownEndpoints/1"));

        var exitCode = await harness.Run(GuidedMigrationArguments.Prompting, "y", "y", "y");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(harness.StepHeadings, Is.EqualTo(new[] { "1. Configuration", "2. Checks", "3. Rows to copy", "4. Start the copy", "5. Copying required data", "6. Verify" }));
            Assert.That(harness.Output, Does.Contain("Stop ServiceControl and every ingestion worker. Continue? [y/N]"));
            Assert.That(harness.Output, Does.Match(@"Not counted here, .*:\r?\n   UnresolvedFailedMessages\r?\n   GroupComments\r?\n   EventLog\r?\n   ArchivedAndResolvedFailedMessages\r?\n\r?\n4\. Start the copy"),
                "the operator sees what the counts leave out before the copy starts");
            Assert.That(harness.Output, Does.Match(@"ServiceControl still has to copy .*:\r?\n   UnresolvedFailedMessages\r?\n   GroupComments\r?\n   EventLog\r?\n   ArchivedAndResolvedFailedMessages\r?\nKeep RavenDB running"),
                "a clean run must not read as if all the data has moved");
        }
    }

    [Test]
    public async Task Answering_no_to_the_stop_question_opens_nothing()
    {
        var harness = new GuidedMigrationHarness();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await harness.Run(GuidedMigrationArguments.Prompting, "n"), Is.EqualTo(1));
            Assert.That(harness.Readiness.ChecksRequested, Is.Zero);
            Assert.That(harness.Source.Opened, Is.False);
        }
    }

    [Test]
    public async Task Answering_no_to_start_the_copy_writes_nothing_and_exits_1()
    {
        var harness = new GuidedMigrationHarness();
        harness.Source.Seed(MigrationCategoryIds.KnownEndpoints, GuidedMigrationHarness.Row("KnownEndpoints/1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await harness.Run(GuidedMigrationArguments.Prompting, "y", "y", "n"), Is.EqualTo(1));
            Assert.That(await harness.Store.ReadAll(), Is.Empty, "no checkpoint is seeded before the operator says yes");
            Assert.That(MigrationCategoryRegistry.All.SelectMany(category => harness.Target.RowsHandedToWrite(category.Id)), Is.Empty, "no category is handed a row to write");
        }
    }

    [Test]
    public async Task A_row_the_source_gains_behind_the_cursor_during_the_copy_is_reported_as_not_read()
    {
        var harness = new GuidedMigrationHarness();
        harness.Source.Seed(MigrationCategoryIds.KnownEndpoints, GuidedMigrationHarness.Row("KnownEndpoints/1"), GuidedMigrationHarness.Row("KnownEndpoints/2"));
        var gained = false;
        harness.Target.BeforeWrite = checkpoint =>
        {
            if (!gained && checkpoint.CategoryId == MigrationCategoryIds.KnownEndpoints)
            {
                gained = true;
                harness.Source.Seed(MigrationCategoryIds.KnownEndpoints, GuidedMigrationHarness.Row("KnownEndpoints/0"), GuidedMigrationHarness.Row("KnownEndpoints/1"), GuidedMigrationHarness.Row("KnownEndpoints/2"));
            }
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await harness.Run(GuidedMigrationArguments.Unattended), Is.EqualTo(2), "a writer left running added a row the copy had already passed");
            Assert.That(harness.Output, Does.Match(@"(?m)^KnownEndpoints\s+3\s+2\s.*ROWS NOT READ"));
            Assert.That(harness.Output, Does.Contain("Keep RavenDB running"));
        }
    }

    [Test]
    public async Task A_settled_run_whose_source_will_not_open_writes_no_optional_row_skips_verify_and_exits_2()
    {
        var harness = new GuidedMigrationHarness();
        await harness.SettleEveryRequiredCategory();
        harness.Source.OpenFailure = new TimeoutException("RavenDB stopped answering");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await harness.Run(GuidedMigrationArguments.Unattended), Is.EqualTo(2));
            Assert.That(harness.Output, Does.Match(@"(?m)^   \[skip\] the migration source opens .*RavenDB stopped answering"));
            Assert.That(harness.Output, Does.Contain("Verify skipped"));
            Assert.That(harness.Output, Does.Not.Contain("in the background"), "the source must open again first");
            Assert.That((await harness.Store.ReadAll()).Where(checkpoint => MigrationCategoryRegistry.KindOf(checkpoint.CategoryId) == MigrationCategoryKind.Optional), Is.Empty,
                "only the copy step seeds optional rows, and a settled run does not copy");
        }
    }

    [Test]
    public async Task The_offline_command_seeds_no_optional_row_and_a_settled_run_still_exits_0()
    {
        var harness = new GuidedMigrationHarness();
        // This build's source cannot read the optional categories, so this stands in for a later source that can.
        harness.Source.Unsupported.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await harness.Run(GuidedMigrationArguments.Unattended), Is.Zero, "the optional categories have not started, and that is not a fault");
            Assert.That(await harness.Store.ReadAll(), Has.None.Matches<MigrationCheckpoint>(checkpoint => MigrationCategoryRegistry.KindOf(checkpoint.CategoryId) == MigrationCategoryKind.Optional),
                "ServicePulse starts every optional category, so the offline command saves no row for one");
        }

        var startedAt = harness.Clock.GetUtcNow().UtcDateTime;
        await harness.Store.Upsert(new MigrationCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress, null, 0, 0, null, null, startedAt, startedAt, null, null));
        await harness.Store.Upsert(new MigrationCheckpoint(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.Complete, null, 0, 0, null, null, startedAt, startedAt, startedAt, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await harness.Run(GuidedMigrationArguments.Unattended), Is.Zero, "an optional category still copying belongs to ServicePulse, not to the offline command");
            Assert.That(harness.StepHeadings, Is.EqualTo(new[] { "1. Configuration", "2. Checks", "3. Verify" }));
            Assert.That(harness.Source.CountedCategories, Does.Not.Contain(MigrationCategoryIds.EventLog), "counting it would read the whole category for nothing");
            Assert.That(harness.Output, Does.Not.Match(@"(?m)^EventLog\s"));
            Assert.That(harness.Output, Does.Match(@"ServiceControl still has to copy .*:\r?\n   GroupComments\r?\n   EventLog\r?\n   ArchivedAndResolvedFailedMessages\r?\nKeep RavenDB running"),
                "a Done category needs RavenDB no longer, and one still copying does");
        }

        await harness.Store.Upsert(await harness.Store.Read(MigrationCategoryIds.EventLog) with { State = MigrationCategoryState.Complete, SettledAt = startedAt });

        foreach (var categoryId in new[] { MigrationCategoryIds.GroupComments, MigrationCategoryIds.ArchivedAndResolvedFailedMessages })
        {
            await harness.Store.Upsert(new MigrationCheckpoint(categoryId, MigrationCategoryState.Abandoned, null, 0, 0, null, null, startedAt, startedAt, startedAt, null));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await harness.Run(GuidedMigrationArguments.Unattended), Is.Zero);
            Assert.That(harness.Output, Does.Not.Contain("in the background"), "nothing is left that needs RavenDB");
        }
    }

    [Test]
    public void A_RavenDB_target_is_refused_naming_StorageType_before_any_service_is_resolved() =>
        Assert.That(async () => await MigrateCommand.Run(new Settings(storageType: PersistenceFactory.MigrationSourcePersistenceType), GuidedMigrationArguments.Unattended,
                new MigrationConsole(TextReader.Null, new StringWriter(), inputRedirected: true, canRedraw: false)),
            Throws.Exception.With.Message.Contain("StorageType"), "the RavenDB persistence registers no migration target, so resolving one first would hide the advice");
}
