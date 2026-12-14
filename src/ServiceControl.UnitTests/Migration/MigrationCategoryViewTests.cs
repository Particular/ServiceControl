#nullable enable
namespace ServiceControl.UnitTests.Migration;

using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationCategoryViewTests
{
    [Test]
    public void A_document_id_cursor_on_a_windowed_row_gives_no_copied_back_to_date()
    {
        var view = MigrationCategoryView.From(Row(MigrationCategoryIds.EventLog, MigrationCategoryState.InProgress) with { Cursor = "EventLogItems/120012" }, MigrationCategoryRegistry.Find(MigrationCategoryIds.EventLog), copyable: true);

        Assert.That(view.CopiedBackTo, Is.Null);
    }

    static MigrationCheckpoint Row(string categoryId, MigrationCategoryState state) =>
        new(categoryId, state, null, 0, 0, null, null, null, null, null, null);
}
