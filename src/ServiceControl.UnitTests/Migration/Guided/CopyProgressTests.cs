namespace ServiceControl.UnitTests.Migration.Guided;

using System.IO;
using NUnit.Framework;
using ServiceControl.Migration.Guided;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class CopyProgressTests
{
    [Test]
    public void A_Done_category_below_its_total_reads_100_percent()
    {
        var checkpoint = Checkpoint(MigrationCategoryState.Complete, copied: 97, total: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CopyProgress.Percent(checkpoint), Is.EqualTo(100));
            Assert.That(FinishedLine(checkpoint), Does.Contain("97 / 100").And.Contain("100%"));
        }
    }

    [Test]
    public void A_Failed_category_below_its_total_reads_its_real_share()
    {
        var checkpoint = Checkpoint(MigrationCategoryState.CompleteWithErrors, copied: 97, total: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CopyProgress.Percent(checkpoint), Is.EqualTo(97));
            Assert.That(FinishedLine(checkpoint), Does.Contain(" 97%"));
        }
    }

    [Test]
    public void A_copying_category_reads_its_real_share()
    {
        var checkpoint = Checkpoint(MigrationCategoryState.InProgress, copied: 97, total: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CopyProgress.Percent(checkpoint), Is.EqualTo(97));
            Assert.That(FinishedLine(checkpoint), Does.Contain(" 97%"));
        }
    }

    static MigrationCheckpoint Checkpoint(MigrationCategoryState state, long copied, long total) =>
        new(MigrationCategoryIds.EventLog, state, null, copied, 0, total, null, null, null, null, null);

    static string FinishedLine(MigrationCheckpoint checkpoint)
    {
        var output = new StringWriter();
        new CopyProgress(new MigrationConsole(TextReader.Null, output, true, false)).Finish(checkpoint);
        return output.ToString();
    }
}
