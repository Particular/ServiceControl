namespace ServiceControl.UnitTests.Migration;

using System;
using NUnit.Framework;
using ServiceControl.Configuration;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
[NonParallelizable]
class MigrationEngineOptionsTests
{
    static readonly SettingsRootNamespace Namespace = new("ServiceControl");

    [TearDown]
    public void ClearEnvironmentVariables()
    {
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_THROTTLEPAUSEMILLISECONDS", null);
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_HALTTHRESHOLDPERCENT", null);
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_HALTTHRESHOLDMINIMUM", null);
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_EVENTLOGWINDOW", null);
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_ARCHIVEDANDRESOLVEDFAILEDMESSAGESWINDOW", null);
    }

    static MigrationEngineOptions Read() => MigrationEngineOptions.FromSettings(Namespace);

    [Test]
    public void Defaults_match_the_contract_when_nothing_is_configured()
    {
        var options = Read();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.ThrottlePause, Is.EqualTo(TimeSpan.FromMilliseconds(100)));
            Assert.That(options.HaltThresholdPercent, Is.EqualTo(5));
            Assert.That(options.HaltThresholdMinimum, Is.EqualTo(100));
            Assert.That(options.BodyRetryBackoff, Is.EqualTo(TimeSpan.FromMilliseconds(200)));
        }
    }

    [Test]
    public void Reads_configured_values_from_environment_variables()
    {
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_THROTTLEPAUSEMILLISECONDS", "2500");
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_HALTTHRESHOLDPERCENT", "10");
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_HALTTHRESHOLDMINIMUM", "50");

        var options = Read();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.ThrottlePause, Is.EqualTo(TimeSpan.FromMilliseconds(2500)));
            Assert.That(options.HaltThresholdPercent, Is.EqualTo(10));
            Assert.That(options.HaltThresholdMinimum, Is.EqualTo(50));
        }
    }

    [Test]
    public void The_window_settings_are_not_read()
    {
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_EVENTLOGWINDOW", "a week");
        Environment.SetEnvironmentVariable("SERVICECONTROL_MIGRATION_ARCHIVEDANDRESOLVEDFAILEDMESSAGESWINDOW", "-1.00:00:00");

        Assert.DoesNotThrow(() => Read());
    }
}
