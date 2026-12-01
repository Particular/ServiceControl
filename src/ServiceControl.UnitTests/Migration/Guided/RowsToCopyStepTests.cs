namespace ServiceControl.UnitTests.Migration.Guided;

using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Migration;
using ServiceControl.Migration.Guided;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class RowsToCopyStepTests
{
    [Test]
    public async Task The_rows_step_counts_each_category_once_and_the_copy_saves_that_total_first_and_ends_with_a_line_per_category()
    {
        var harness = new GuidedMigrationHarness();
        harness.Source.Seed(MigrationCategoryIds.KnownEndpoints, GuidedMigrationHarness.Row("KnownEndpoints/1"), GuidedMigrationHarness.Row("KnownEndpoints/2"));
        var copyableRequired = MigrationCategoryRegistry.All
            .Where(category => category.Kind == MigrationCategoryKind.Required)
            .Select(category => category.Id)
            .Intersect(MigrationStartup.CopyableCategoryIds(harness.Source.SupportedCategoryIds, harness.Target.SupportedCategoryIds));
        long? totalAtFirstWrite = null;
        harness.Target.BeforeWrite = checkpoint => totalAtFirstWrite ??= checkpoint.SourceTotal;

        await harness.Run(GuidedMigrationArguments.Unattended);

        var copyStep = harness.Output[harness.Output.IndexOf("Copying required data", StringComparison.Ordinal)..];
        var shown = Regex.Matches(copyStep, @"(?m)^   (\S+)\s+\d+ / ").Select(match => match.Groups[1].Value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.StepHeadings, Does.Contain("3. Rows to copy"));
            Assert.That(harness.Output, Does.Match(@"(?m)^   KnownEndpoints\s+2\r?$"));
            Assert.That(copyableRequired.Select(id => harness.Source.CountedCategories.Count(counted => counted == id)), Is.Not.Empty.And.All.EqualTo(2),
                "step 3 counts each copyable required category once and verify counts it again after the copy, so an empty list fails too");
            Assert.That(totalAtFirstWrite, Is.EqualTo(2), "the source total is saved before the first row is written");
            Assert.That(copyStep, Does.Match(@"(?m)^   KnownEndpoints\s+2 / 2\s+100%  Done\s*$"));
            Assert.That(shown, Is.EqualTo(MigrationCategoryRegistry.All.Where(category => category.Kind == MigrationCategoryKind.Required).OrderBy(category => category.Order).Select(category => category.Id)));
        }
    }

    [Test]
    public async Task A_resume_lists_only_the_categories_that_are_not_settled()
    {
        var harness = new GuidedMigrationHarness();
        await harness.Store.Upsert(new MigrationCheckpoint(MigrationCategoryIds.KnownEndpoints, MigrationCategoryState.Complete, null, 0, 0, null, null, null, null, DateTime.UtcNow, null));

        await harness.Run(GuidedMigrationArguments.Unattended);
        var rowsStep = harness.Output.Split("Rows to copy")[1].Split("Copying required data")[0];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rowsStep, Does.Not.Contain("KnownEndpoints"));
            Assert.That(rowsStep, Does.Contain("EndpointSettings"));
        }
    }
}
