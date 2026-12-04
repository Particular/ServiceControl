namespace ServiceControl.Migration.AcceptanceTests;

using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Api.Contracts;
using ServiceControl.Infrastructure.WebApi;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
[NonParallelizable]
class When_a_retention_purge_is_requested_during_the_background_copy : MigrationAcceptanceTest
{
    [Test]
    public async Task The_purge_answers_400_naming_the_unfinished_category_and_runs_nothing()
    {
        await SeedSourceKnownEndpoints("Sales");
        await RunRequiredCopy();
        // A Halted optional category stays unfinished, so retention stays paused.
        await SeedCheckpoint(MigrationCategoryIds.EventLog, MigrationCategoryState.Halted);

        using var purge = await HttpClient.PostAsJsonAsync("api/maintenance/retention/purge", new RetentionPurgeRequest(), SerializerOptions.Default);
        var body = await purge.Content.ReadFromJsonAsync<RetentionPurgeResponse>(SerializerOptions.Default);

        using var statusResponse = await HttpClient.GetAsync("api/maintenance/retention/purge/status");
        var status = await statusResponse.Content.ReadFromJsonAsync<RetentionPurgeStatusResponse>(SerializerOptions.Default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(purge.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(body.Status, Is.EqualTo(RetentionPurgeStatus.Error));
            Assert.That(body.Reason, Does.Contain(MigrationCategoryIds.EventLog));
            Assert.That(body.StartedAt, Is.Null);
            Assert.That(statusResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(status.IsRunning, Is.False);
            Assert.That(status.LastStartedAt, Is.Null, "a refused purge is not a run");
            Assert.That(status.LastOutcome, Is.Null);
        }
    }
}
