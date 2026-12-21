using Microsoft.Extensions.Logging.Abstractions;
using NServiceBus;
using NUnit.Framework;
using TestingTool.SagaTimeouts;
using TestingTool.Tests.Smoke;

namespace TestingTool.Tests.SagaTimeouts;

public class SagaTimeoutsScenarioRunnerTests
{
    sealed class FakeEndpoint(string? setupError, IMessageSession session) : ISagaTimeoutsEndpoint
    {
        public Task<string?> EnsureStartedAsync(CancellationToken ct) => Task.FromResult(setupError);

        public IMessageSession Session => session;
    }

    static ScenarioRunner CreateRunner(ISagaTimeoutsEndpoint endpoint) => new(
        new FakeMessageSession(),
        new ScenarioRegistry([new SagaTimeoutsScenario("shard")]),
        new TestingToolMetrics(),
        TelemetrySetup.CreateMeter(),
        NullLogger<ScenarioRunner>.Instance,
        endpoint);

    [Test]
    public async Task A_setup_error_fails_the_start_and_leaves_the_scenario_idle()
    {
        var runner = CreateRunner(new FakeEndpoint("The primary has no timeout management", new FakeMessageSession()));

        var error = await runner.StartAsync(SagaTimeoutsScenario.ScenarioName, null, null, null, CancellationToken.None);

        Assert.That(error, Is.EqualTo("The primary has no timeout management"));
        Assert.That(runner.GetSnapshot().Single().Running, Is.False);
    }

    [Test]
    public async Task Start_sends_the_first_saga_at_once_and_Stop_ends_the_run()
    {
        var session = new FakeMessageSession();
        var runner = CreateRunner(new FakeEndpoint(null, session));

        var error = await runner.StartAsync(SagaTimeoutsScenario.ScenarioName, null, TimeSpan.FromSeconds(30), null, CancellationToken.None);
        var info = runner.GetSnapshot().Single();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.Sent.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.That(error, Is.Null);
        Assert.That(info.Running, Is.True);
        Assert.That(session.Sent.Select(s => s.Message), Has.Exactly(1).TypeOf<StartManagedTimeoutSaga>());
        Assert.That(runner.TryStop(SagaTimeoutsScenario.ScenarioName), Is.True);
        Assert.That(runner.GetSnapshot().Single().Running, Is.False);
    }
}
