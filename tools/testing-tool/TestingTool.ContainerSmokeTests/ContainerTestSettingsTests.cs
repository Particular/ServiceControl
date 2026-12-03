namespace TestingTool.ContainerSmokeTests;

using NUnit.Framework;

/// <summary>These need no Docker, but they run under the same filter as the rest of the project.</summary>
class ContainerTestSettingsTests
{
    static ContainerTestSettings Load(params (string Key, string Value)[] env) =>
        ContainerTestSettings.Load(env.ToDictionary(e => e.Key, e => e.Value));

    [Test]
    public void Instance_settings_override_common_settings_which_override_defaults()
    {
        var settings = Load(("TRANSPORTTYPE", "RabbitMQ.QuorumConventionalRouting"), ("CONNECTIONSTRING", "host=rabbit"), ("SC_CONTAINER_TESTS_AUDIT_CONNECTIONSTRING", "host=other"));

        var primary = ContainerTestSettings.Merge(new Dictionary<string, string> { ["TRANSPORTTYPE"] = "default", ["X"] = "1" }, settings.Common, settings.Primary);
        var audit = ContainerTestSettings.Merge(new Dictionary<string, string>(), settings.Common, settings.Audit);

        Assert.Multiple(() =>
        {
            Assert.That(primary["TRANSPORTTYPE"], Is.EqualTo("RabbitMQ.QuorumConventionalRouting"));
            Assert.That(primary["X"], Is.EqualTo("1"));
            Assert.That(primary["CONNECTIONSTRING"], Is.EqualTo("host=rabbit"));
            Assert.That(audit["CONNECTIONSTRING"], Is.EqualTo("host=other"));
        });
    }

    [TestCase("TRANSPORTTYPE")]
    [TestCase("SERVICECONTROL_TRANSPORTTYPE")]
    public void Prefixed_transport_names_are_found(string name)
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, $"# comment\nexport {name}=\"SQLServer\"\nCONNECTIONSTRING=Server=x;Database=y\n");

        try
        {
            var settings = Load(("SC_CONTAINER_TESTS_CONFIG", path));

            Assert.Multiple(() =>
            {
                Assert.That(settings.TransportType, Is.EqualTo("SQLServer"));
                Assert.That(settings.TransportConnectionString, Is.EqualTo("Server=x;Database=y"));
                Assert.That(settings.FindProblem(), Is.Null);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(null, null)]
    [TestCase("RabbitMQ", null)]
    [TestCase(null, "host=rabbit")]
    [TestCase("LearningTransport", "anything")]
    public void Settings_that_would_use_the_learning_transport_are_a_problem(string? type, string? connectionString)
    {
        var env = new List<(string, string)>();
        if (type is not null)
        {
            env.Add(("TRANSPORTTYPE", type));
        }

        if (connectionString is not null)
        {
            env.Add(("CONNECTIONSTRING", connectionString));
        }

        Assert.That(Load([.. env]).FindProblem(), Is.Not.Null);
    }

    [Test]
    public void Mounts_are_parsed() =>
        Assert.That(Load(("SC_CONTAINER_TESTS_MOUNTS", "/a:/b:ro;/c:/d")).Mounts,
            Is.EqualTo(new[] { new ContainerTestSettings.Mount("/a", "/b", true), new ContainerTestSettings.Mount("/c", "/d", false) }));

    [Test]
    public void A_bad_mount_is_rejected() =>
        Assert.Throws<FormatException>(() => Load(("SC_CONTAINER_TESTS_MOUNTS", "/a")));
}
