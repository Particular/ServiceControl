namespace ServiceControl.UnitTests.Migration;

using System;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Particular.Approvals;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Migration.Fakes;

[TestFixture]
class MigrationEngineCategorySelectionTests
{
    static MigrationEngine BuildEngine()
    {
        var checkpointStore = new InMemoryMigrationCheckpointStore();
        var target = new InMemoryMigrationTarget(checkpointStore);
        var options = new MigrationEngineOptions(TimeSpan.FromSeconds(1), 5, 100);
        return new MigrationEngine(new InMemoryMigrationSource(), target, checkpointStore, new FakeTimeProvider(), options, NullLogger<MigrationEngine>.Instance);
    }

    static string Describe(MigrationCategory category) =>
        $"{category.Kind} {category.Order}: {category.Id}"
        + (category.CarriesBodies ? ", with bodies" : string.Empty)
        + (category.MustFollow is null ? string.Empty : $", after {category.MustFollow}");

    [Test]
    public void Every_category_runs_in_a_fixed_order()
    {
        var engine = BuildEngine();

        var runOrder = engine.SelectCategories(MigrationCategoryKind.Required)
            .Concat(engine.SelectCategories(MigrationCategoryKind.Optional))
            .Select(Describe);

        Approver.Verify(string.Join(Environment.NewLine, runOrder));
    }
}
