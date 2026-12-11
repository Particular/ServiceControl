namespace ServiceControl.TimeoutManagement.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using ServiceControl.TimeoutManagement.Api;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Setup;

[TestFixture]
class ProvisioningTests
{
    static readonly TimeoutManagementSettings Settings = new() { Queue = "Particular.ServiceControl.timeouts" };

    sealed class FakeMigrator : ITimeoutManagementDatabaseMigrator
    {
        public Exception MigrationFailure { get; init; }
        public bool Marked { get; private set; }
        public bool Applied { get; private set; }

        public Task ApplyMigrations(CancellationToken cancellationToken = default)
        {
            if (MigrationFailure is not null)
            {
                throw MigrationFailure;
            }

            Applied = true;
            return Task.CompletedTask;
        }

        public Task<bool> HasPendingMigrations(CancellationToken cancellationToken = default) => Task.FromResult(!Applied);

        public Task MarkSetupComplete(CancellationToken cancellationToken = default)
        {
            Marked = true;
            return Task.CompletedTask;
        }
    }

    sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Test]
    public async Task A_successful_setup_creates_the_schema_and_the_queue_and_records_that_it_finished()
    {
        var migrator = new FakeMigrator();
        var queues = new List<string>();

        var outcome = await new TimeoutManagementProvisioner(migrator, new CapturingLogger())
            .Provision(Settings, "timeouts", (queue, _) => { queues.Add(queue); return Task.CompletedTask; }, throwOnFailure: false);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ProvisioningOutcome.Complete));
            Assert.That(queues, Is.EqualTo(new[] { "Particular.ServiceControl.timeouts" }));
            Assert.That(migrator.Marked, Is.True);
        });
    }

    [Test]
    public async Task A_schema_that_cannot_be_created_is_a_warning_that_names_the_schema_and_the_fix_and_records_nothing()
    {
        var migrator = new FakeMigrator { MigrationFailure = new InvalidOperationException("CREATE SCHEMA permission denied in database 'sc'") };
        var logger = new CapturingLogger();
        var queued = false;

        var outcome = await new TimeoutManagementProvisioner(migrator, logger)
            .Provision(Settings, "timeouts", (_, _) => { queued = true; return Task.CompletedTask; }, throwOnFailure: false);

        var warning = logger.Entries.Single();
        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ProvisioningOutcome.SchemaFailed));
            Assert.That(migrator.Marked, Is.False, "the component stays inactive at startup");
            Assert.That(queued, Is.False);
            Assert.That(warning.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(warning.Message, Does.Contain("'timeouts'").And.Contain("CREATE SCHEMA").And.Contain("permission denied").And.Contain("TimeoutManagement/Enabled").And.Contain("--setup"));
        });
    }

    [Test]
    public async Task A_queue_that_cannot_be_created_is_a_warning_that_names_the_queue_and_records_nothing()
    {
        var migrator = new FakeMigrator();
        var logger = new CapturingLogger();

        var outcome = await new TimeoutManagementProvisioner(migrator, logger)
            .Provision(Settings, "timeouts", (_, _) => throw new UnauthorizedAccessException("not allowed to create queues"), throwOnFailure: false);

        var warning = logger.Entries.Single();
        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ProvisioningOutcome.QueueFailed));
            Assert.That(migrator.Applied, Is.True, "the schema is there, so a later setup only has to create the queue");
            Assert.That(migrator.Marked, Is.False);
            Assert.That(warning.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(warning.Message, Does.Contain("'Particular.ServiceControl.timeouts'").And.Contain("not allowed to create queues").And.Contain("create the queue"));
        });
    }

    [Test]
    public async Task Skipped_queue_creation_leaves_the_queue_to_the_operator_and_finishes()
    {
        var migrator = new FakeMigrator();

        var outcome = await new TimeoutManagementProvisioner(migrator, new CapturingLogger()).Provision(Settings, "timeouts", null, throwOnFailure: false);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(ProvisioningOutcome.Complete));
            Assert.That(migrator.Marked, Is.True);
        });
    }

    [Test]
    public void The_dedicated_host_fails_its_setup_instead()
    {
        Assert.ThrowsAsync<InvalidOperationException>(() => new TimeoutManagementProvisioner(new FakeMigrator { MigrationFailure = new InvalidOperationException("denied") }, new CapturingLogger())
            .Provision(Settings, "timeouts", null, throwOnFailure: true));
        Assert.ThrowsAsync<UnauthorizedAccessException>(() => new TimeoutManagementProvisioner(new FakeMigrator(), new CapturingLogger())
            .Provision(Settings, "timeouts", (_, _) => throw new UnauthorizedAccessException(), throwOnFailure: true));
    }

    [Test]
    public void An_inactive_component_serves_no_routes()
    {
        var model = new ApplicationModel();
        foreach (var type in new[] { typeof(TimeoutsController), typeof(ProtocolController), typeof(ProvisioningTests) })
        {
            model.Controllers.Add(new ControllerModel(type.GetTypeInfo(), []));
        }

        new RemoveTimeoutManagementRoutesConvention().Apply(model);

        Assert.That(model.Controllers.Select(c => c.ControllerType.AsType()), Is.EqualTo(new[] { typeof(ProvisioningTests) }), "only controllers of other components stay");
    }
}
