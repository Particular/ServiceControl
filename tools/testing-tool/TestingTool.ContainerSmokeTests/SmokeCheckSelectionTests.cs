namespace TestingTool.ContainerSmokeTests;

using NUnit.Framework;
using TestingTool.Smoke;

class SmokeCheckSelectionTests
{
    static readonly IReadOnlyList<SmokeCheck> Checks =
    [
        new("error-large-body", "e", "e", (_, _) => Task.CompletedTask),
        new("audit-large-body", "a", "a", (_, _) => Task.CompletedTask),
        new("other", "o", "o", (_, _) => Task.CompletedTask)
    ];

    static IEnumerable<string> Ids(string? commonStorage, params (string Key, string Value)[] env) =>
        IdsFromConfig(commonStorage is null ? "" : $"STORAGETYPE={commonStorage}\n", env);

    static IEnumerable<string> IdsFromConfig(string config, params (string Key, string Value)[] env)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, config);
            var settings = ContainerTestSettings.Load(env.Append(("SC_CONTAINER_TESTS_CONFIG", path)).ToDictionary(e => e.Item1, e => e.Item2));
            return SmokeCheckSelection.Select(Checks, settings).Select(c => c.Id).ToList();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("RavenDB")]
    [TestCase("ravendb")]
    public void Ravendb_audit_storage_excludes_only_audit_large_body(string storage) =>
        Assert.That(Ids(storage), Is.EqualTo(new[] { "error-large-body", "other" }));

    [TestCase("SQLServer")]
    [TestCase("PostgreSQL")]
    public void Sql_audit_storage_keeps_every_check(string storage) =>
        Assert.That(Ids(storage), Is.EqualTo(new[] { "error-large-body", "audit-large-body", "other" }));

    [Test]
    public void Audit_prefixed_storage_takes_precedence_and_primary_prefixed_storage_is_ignored()
    {
        Assert.Multiple(() =>
        {
            Assert.That(IdsFromConfig("SERVICECONTROL_STORAGETYPE=RavenDB\n", ("SC_CONTAINER_TESTS_AUDIT_STORAGETYPE", "PostgreSQL")), Does.Contain("audit-large-body"));
            Assert.That(IdsFromConfig("STORAGETYPE=PostgreSQL\nSERVICECONTROL_AUDIT_STORAGETYPE=RavenDB\n"), Does.Not.Contain("audit-large-body"));
            Assert.That(IdsFromConfig("STORAGETYPE=RavenDB\n", ("SC_CONTAINER_TESTS_AUDIT_SERVICECONTROL_AUDIT_STORAGETYPE", "PostgreSQL")), Does.Contain("audit-large-body"));
        });
    }

    [Test]
    public void Audit_override_decides_independently_of_the_primary_storage()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Ids("SQLServer", ("SC_CONTAINER_TESTS_AUDIT_STORAGETYPE", "RavenDB")), Does.Not.Contain("audit-large-body"));
            Assert.That(Ids("RavenDB", ("SC_CONTAINER_TESTS_AUDIT_STORAGETYPE", "PostgreSQL")), Does.Contain("audit-large-body"));
            Assert.That(Ids("RavenDB", ("SC_CONTAINER_TESTS_PRIMARY_STORAGETYPE", "SQLServer")), Does.Not.Contain("audit-large-body"));
            Assert.That(Ids(null, ("SC_CONTAINER_TESTS_PRIMARY_STORAGETYPE", "RavenDB")), Does.Contain("audit-large-body"));
        });
    }
}
