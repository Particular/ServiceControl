namespace ServiceControl.UnitTests.Licensing;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Particular.LicensingComponent.Contracts;
using Particular.ServiceControl.Licensing;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Infrastructure;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Monitoring.HeartbeatMonitoring;
using ServiceControl.UnitTests.Infrastructure.Api;
using Answer = ServiceControl.UnitTests.Infrastructure.Api.FakeAuditInstances.Answer;

[TestFixture]
class ConfigurationApiRemoteEnvironmentTests
{
    [Test]
    public async Task Reads_the_machine_hash_and_the_store_from_an_audit_response()
    {
        var body = $$"""
            {
              "environment_data": { "Storage.Type": "SQLServer" },
              "machine_name_hash": "{{MachineIdentity.Hash}}",
              "storage_identity": { "engine": "SQLServer", "server_hash": "s", "database_hash": "d", "schema_hash": "x" }
            }
            """;
        var (api, _) = Api(target => target == "environment" ? Answer.Json(body) : Answer.WithStatus(404));

        var environment = (await api.GetRemoteEnvironments()).Single().EnvironmentData;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment, Does.ContainKey("Storage.Type").WithValue("SQLServer"));
            Assert.That(environment, Does.ContainKey("SameMachine").WithValue(MachineIdentity.Hash == MachineIdentity.NotApplicable ? "NotApplicable" : "True"));
            Assert.That(environment, Does.ContainKey(AuditEnvironmentMetadata.DatabaseKey).WithValue("s/d/x"));
        }
    }

    [Test]
    public async Task Logs_a_warning_and_reports_nothing_when_the_body_is_not_json()
    {
        var (api, logger) = Api(_ => Answer.Json("<html>proxy error</html>"));

        var environment = (await api.GetRemoteEnvironments()).Single().EnvironmentData;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment, Is.Null);
            Assert.That(logger.Warnings, Has.Count.EqualTo(1));
            Assert.That(logger.Warnings.Single().Message, Does.Contain(RemoteRoot));
            Assert.That(logger.Warnings.Single().Exception, Is.Not.Null);
        }
    }

    [Test]
    public async Task Reports_nothing_rather_than_half_the_data_when_a_value_cannot_be_read()
    {
        var body = """
            {
              "environment_data": { "Storage.Type": "SQLServer", "Storage.SizeGB": 40 },
              "storage_identity": { "engine": "SQLServer", "server_hash": "s", "database_hash": "d", "schema_hash": "x" }
            }
            """;
        var (api, logger) = Api(_ => Answer.Json(body));

        var environment = (await api.GetRemoteEnvironments()).Single().EnvironmentData;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment, Is.Null);
            Assert.That(logger.Warnings, Has.Count.EqualTo(1));
        }
    }

    [TestCase(500, 1)]
    [TestCase(404, 0)]
    public async Task Logs_a_warning_for_an_error_status_but_not_for_an_instance_without_the_endpoint(int status, int expectedWarnings)
    {
        var (api, logger) = Api(_ => Answer.WithStatus(status));

        var environment = (await api.GetRemoteEnvironments()).Single().EnvironmentData;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment, Is.Null);
            Assert.That(logger.Warnings, Has.Count.EqualTo(expectedWarnings));
        }
    }

    [Test]
    public async Task Logs_a_warning_for_an_instance_that_cannot_be_reached()
    {
        var (api, logger) = Api(_ => Answer.Unreachable());

        var environment = (await api.GetRemoteEnvironments()).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.EnvironmentData, Is.Null);
            Assert.That(environment.ApiUri, Is.EqualTo(RemoteRoot), "the address as RemoteInstances lists it");
            Assert.That(logger.Warnings, Has.Count.EqualTo(1));
        }
    }

    const string RemoteRoot = "http://audit.example:44444/";

    static (ConfigurationApi Api, RecordingLogger Logger) Api(Func<string, Answer> respond)
    {
        var logger = new RecordingLogger();
        var api = new ConfigurationApi(new ActiveLicense(null, NullLogger<ActiveLicense>.Instance), new Settings(), new FakeAuditInstances(($"{RemoteRoot}api/", respond)), new MassTransitConnectorHeartbeatStatus(), [], logger);

        return (api, logger);
    }

    class RecordingLogger : ILogger<ConfigurationApi>
    {
        public List<(string Message, Exception Exception)> Warnings { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add((formatter(state, exception), exception));
            }
        }
    }
}
