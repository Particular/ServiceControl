using NUnit.Framework;
using TestingTool.SagaTimeouts;

namespace TestingTool.Tests.SagaTimeouts;

public class SagaTimeoutsSetupTests
{
    [TestCase("""{"settings":{"ErrorQueue":"error","TimeoutManagementQueue":"Particular.ServiceControl.timeouts"}}""", "Particular.ServiceControl.timeouts")]
    [TestCase("""{"TimeoutManagementQueue":"sc.timeouts"}""", "sc.timeouts")]
    [TestCase("""{"settings":{"ErrorQueue":"error"}}""", null)]
    [TestCase("""{"settings":{"TimeoutManagementQueue":""}}""", null)]
    [TestCase("""{"settings":{"TimeoutManagementQueue":5}}""", null)]
    [TestCase("[]", null)]
    [TestCase("not json", null)]
    public void Reads_the_timeout_management_queue_from_the_connection_details(string json, string? expected) =>
        Assert.That(SagaTimeoutsSetup.FindTimeoutManagementQueue(json), Is.EqualTo(expected));

    [Test]
    public async Task The_stand_in_endpoint_explains_how_to_enable_saga_timeouts()
    {
        var error = await new UnavailableSagaTimeoutsEndpoint().EnsureStartedAsync(CancellationToken.None);

        Assert.That(error, Does.Contain("SagaTimeoutsFeaturePackages"));
    }
}
