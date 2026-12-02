namespace TestingTool.ContainerSmokeTests.Containers;

using TestingTool.ContainerSmokeTests;

using NUnit.Framework;

/// <summary>Starts the containers once for the whole run. Without an image tag every test is skipped.</summary>
[SetUpFixture]
public class ContainerPlatformFixture
{
    internal static ContainerTestSettings Settings { get; private set; } = null!;
    internal static ServiceControlPlatform Platform { get; private set; } = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        Settings = ContainerTestSettings.LoadFromEnvironment();

        if (string.IsNullOrWhiteSpace(Settings.Tag))
        {
            Assert.Ignore("SC_CONTAINER_TESTS_TAG is not set.");
        }

        if (Settings.FindProblem() is { } problem)
        {
            Assert.Fail(problem);
        }

        Platform = await ServiceControlPlatform.Start(Settings, TestContext.CurrentContext.CancellationToken);
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        if (Platform is null)
        {
            return;
        }

        // Always print the logs: a token or credential problem shows up here even when every test passed.
        TestContext.Progress.WriteLine(await Platform.GetLogs());
        await Platform.DisposeAsync();
    }
}
