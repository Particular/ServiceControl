#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Linq;
using NUnit.Framework;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationStatusViewTests
{
    [Test]
    public void An_optional_category_is_selected_when_it_has_a_row_and_a_paused_one_shows_as_Paused()
    {
        var view = MigrationStatusView.Build(
        [
            Row(MigrationCategoryIds.UnresolvedFailedMessages, MigrationCategoryState.InProgress),
            Row(MigrationCategoryIds.ArchivedAndResolvedFailedMessages, MigrationCategoryState.Paused)
        ]);

        var unresolved = view.Single(status => status.Category.Id == MigrationCategoryIds.UnresolvedFailedMessages);
        var eventLog = view.Single(status => status.Category.Id == MigrationCategoryIds.EventLog);
        var archive = view.Single(status => status.Category.Id == MigrationCategoryIds.ArchivedAndResolvedFailedMessages);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unresolved.Selected, Is.True, "ServicePulse selects an optional category by writing its row");
            Assert.That(eventLog.Selected, Is.False, "an optional category with no row has not been started");
            Assert.That(archive.Selected, Is.True);
            Assert.That(archive.CustomerState, Is.EqualTo("Paused"));
            Assert.That(archive.CanBeRetried, Is.False, "a paused category is resumed, not retried");
        }
    }

    static MigrationCheckpoint Row(string categoryId, MigrationCategoryState state) =>
        new(categoryId, state, null, 0, 0, null, null, DateTime.UtcNow, DateTime.UtcNow, null, null);
}
