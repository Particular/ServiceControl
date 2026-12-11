namespace ServiceControl.Migration.AcceptanceTests;

using System.Threading.Tasks;
using NUnit.Framework;

[TestFixture]
[NonParallelizable]
class When_the_host_restarts_after_a_finished_copy : MigrationAcceptanceTest
{
    [Test]
    public async Task A_restart_leaves_a_finished_category_untouched()
    {
        await SeedSourceKnownEndpoints("Sales");
        await SeedSourceEndpointSettings(("Sales", true));

        await MigrateThenRunHost();
        await WaitUntilEveryOptionalCategoryIsFinished();
        var firstRun = await ReadCheckpoint("EndpointSettings");
        var eventLogFirstRun = await ReadCheckpoint("EventLog");

        await RunHostUntilTheApiAnswers();

        var endpointSettings = await ReadCheckpoint("EndpointSettings");

        var eventLog = await ReadCheckpoint("EventLog");

        Assert.Multiple(() =>
        {
            Assert.That(eventLog.Version, Is.EqualTo(eventLogFirstRun.Version), "a restart leaves an optional category the first run started and finished untouched");
            Assert.That(endpointSettings.CopiedCount, Is.EqualTo(1), "a finished category must not be copied again on a restart");
            Assert.That(endpointSettings.Cursor, Is.Not.Null, "a restart must not delete or reset what an earlier run recorded");
            Assert.That(endpointSettings.Version, Is.EqualTo(firstRun.Version), "a row saved again, even unchanged, would have moved its version");
            Assert.That(endpointSettings.StartedAt, Is.EqualTo(firstRun.StartedAt), "a copy run again from scratch would have a new start");
        });
    }
}
