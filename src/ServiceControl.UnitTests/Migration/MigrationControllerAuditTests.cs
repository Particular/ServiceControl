#nullable enable
namespace ServiceControl.UnitTests.Migration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Api;
using ServiceControl.Infrastructure;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.Infrastructure.WebApi;
using ServiceControl.Migration;
using ServiceControl.Migration.Api;
using ServiceControl.Persistence.DataMigration;
using ServiceControl.UnitTests.Recoverability;
using Contracts = ServiceControl.Api.Contracts;

[TestFixture]
class MigrationControllerAuditTests
{
    static readonly AuditUser Operator = new("sub-1", "operator");

    [TestCase("pause")]
    [TestCase("resume")]
    [TestCase("retry")]
    [TestCase("abandon")]
    public async Task An_accepted_category_action_answers_202_and_is_audited_as_a_success_on_the_category(string action)
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var api = new ScriptedMigrationApi(Response(Contracts.MigrationActionOutcome.Accepted));
        var controller = Controller(api, auditLog);

        var result = await Invoke(controller, action);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<AcceptedResult>());
            Assert.That(api.Actions.Single(), Is.EqualTo((action, (string?)MigrationCategoryIds.EventLog)));
            var entry = auditLog.Operations.Single();
            Assert.That(entry.User, Is.EqualTo(Operator));
            Assert.That(entry.Kind, Is.EqualTo(MessageActionKind.Edit));
            Assert.That(entry.Permission, Is.EqualTo(Permissions.ErrorMigrationManage));
            Assert.That(entry.Scope, Is.EqualTo(MessageActionScope.Single), "one category is acted on");
            Assert.That(entry.Resource, Is.EqualTo($"migration:{action}:EventLog"));
            Assert.That(entry.Count, Is.Null);
            Assert.That(entry.OperationId, Is.Not.Empty);
            Assert.That(entry.Success, Is.True);
        }
    }

    [Test]
    public async Task An_accepted_cancel_answers_202_and_is_audited_as_a_success_on_the_whole_copy()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(Response(Contracts.MigrationActionOutcome.Accepted)), auditLog);

        var result = await controller.Cancel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<AcceptedResult>());
            var entry = auditLog.Operations.Single();
            Assert.That(entry.Scope, Is.EqualTo(MessageActionScope.All));
            Assert.That(entry.Resource, Is.EqualTo("migration:cancel"));
            Assert.That(entry.Success, Is.True);
        }
    }

    [Test]
    public async Task An_accepted_acknowledge_answers_202_and_is_audited_as_a_success_on_the_whole_copy()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(Response(Contracts.MigrationActionOutcome.Accepted)), auditLog);

        var result = await controller.Acknowledge();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<AcceptedResult>());
            var entry = auditLog.Operations.Single();
            Assert.That(entry.Permission, Is.EqualTo(Permissions.ErrorMigrationManage));
            Assert.That(entry.Scope, Is.EqualTo(MessageActionScope.All));
            Assert.That(entry.Resource, Is.EqualTo("migration:acknowledge"));
            Assert.That(entry.Success, Is.True);
        }
    }

    [Test]
    public async Task A_refused_acknowledge_answers_409_and_is_audited_as_a_failure()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(Response(Contracts.MigrationActionOutcome.NotAvailable)), auditLog);

        var result = await controller.Acknowledge();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ConflictObjectResult>());
            Assert.That(auditLog.Operations.Single().Success, Is.False);
        }
    }

    [Test]
    public async Task A_start_passes_its_date_on_and_is_audited_with_the_stored_utc_value()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var api = new ScriptedMigrationApi(Response(Contracts.MigrationActionOutcome.Accepted));
        var controller = Controller(api, auditLog);
        var request = JsonSerializer.Deserialize<Contracts.MigrationStartRequest>("""{ "copies_from": "2026-10-01T02:00:00.75+02:00" }""", SerializerOptions.Default)!;

        var result = await controller.Start(MigrationCategoryIds.EventLog, request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<AcceptedResult>());
            Assert.That(api.StartRequests.Single(), Is.EqualTo((MigrationCategoryIds.EventLog, request.CopiesFrom)));
            Assert.That(auditLog.Operations.Single().Resource, Is.EqualTo("migration:start:EventLog=2026-10-01T00:00:00.0000000Z"));
            Assert.That(auditLog.Operations.Single().Scope, Is.EqualTo(MessageActionScope.Single));
        }
    }

    [Test]
    public async Task A_start_without_a_body_passes_no_date_and_is_audited_as_the_default()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var api = new ScriptedMigrationApi(Response(Contracts.MigrationActionOutcome.Accepted));
        var controller = Controller(api, auditLog);

        await controller.Start(MigrationCategoryIds.EventLog, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(api.StartRequests.Single(), Is.EqualTo((MigrationCategoryIds.EventLog, (DateTime?)null)));
            Assert.That(auditLog.Operations.Single().Resource, Is.EqualTo("migration:start:EventLog=default"));
        }
    }

    [TestCase(Contracts.MigrationActionOutcome.InvalidCopiesFrom, 400)]
    [TestCase(Contracts.MigrationActionOutcome.NoSuchCategory, 404)]
    [TestCase(Contracts.MigrationActionOutcome.NotAvailable, 409)]
    [TestCase(Contracts.MigrationActionOutcome.CopyStillStopping, 409)]
    [TestCase(Contracts.MigrationActionOutcome.CheckpointConflict, 409)]
    [TestCase(Contracts.MigrationActionOutcome.NotSupported, 501)]
    public async Task A_refused_action_answers_its_status_and_is_audited_as_a_failure(Contracts.MigrationActionOutcome outcome, int statusCode)
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(Response(outcome)), auditLog);

        var result = await controller.Start(MigrationCategoryIds.EventLog, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ObjectResult>().With.Property(nameof(ObjectResult.StatusCode)).EqualTo(statusCode));
            Assert.That(((ObjectResult)result).Value, Is.InstanceOf<Contracts.MigrationActionResponse>().With.Property(nameof(Contracts.MigrationActionResponse.Outcome)).EqualTo(outcome));
            Assert.That(auditLog.Operations.Single().Success, Is.False, "a refused action changed nothing, and the trail must say so");
        }
    }

    [Test]
    public void An_action_that_throws_is_audited_as_a_failure()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(failure: new InvalidOperationException("The database went away.")), auditLog);

        Assert.That(async () => await controller.Resume(MigrationCategoryIds.EventLog), Throws.InvalidOperationException);
        Assert.That(auditLog.Operations.Single().Success, Is.False);
    }

    [Test]
    public async Task The_status_answers_200_with_an_entity_tag_and_is_not_audited()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(), auditLog);

        var result = await controller.Status();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<OkObjectResult>());
            Assert.That(controller.Response.Headers.ETag.ToString(), Does.StartWith("W/\""));
            Assert.That(auditLog.Operations, Is.Empty);
        }
    }

    [TestCase(Contracts.MigrationCopiesFromOutcome.Changed)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.Unchanged)]
    public async Task A_changed_or_unchanged_date_answers_200_and_is_audited_as_a_success(Contracts.MigrationCopiesFromOutcome outcome)
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var api = new ScriptedMigrationApi(copiesFromResponse: CopiesFromResponse(outcome));
        var controller = Controller(api, auditLog);

        var result = await controller.ChangeCopiesFrom(MigrationCategoryIds.EventLog, new Contracts.MigrationCopiesFromRequest { CopiesFrom = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<OkObjectResult>());
            Assert.That(api.CopiesFromRequests.Single(), Is.EqualTo((MigrationCategoryIds.EventLog, (DateTime?)new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc))));
            var entry = auditLog.Operations.Single();
            Assert.That(entry.User, Is.EqualTo(Operator));
            Assert.That(entry.Kind, Is.EqualTo(MessageActionKind.Edit));
            Assert.That(entry.Permission, Is.EqualTo(Permissions.ErrorMigrationManage));
            Assert.That(entry.Scope, Is.EqualTo(MessageActionScope.Single), "one category is acted on");
            Assert.That(entry.Resource, Is.EqualTo("migration:copies-from:EventLog=2026-10-01T00:00:00.0000000Z"));
            Assert.That(entry.Count, Is.Null);
            Assert.That(entry.OperationId, Is.Not.Empty);
            Assert.That(entry.Success, Is.True);
        }
    }

    [Test]
    public async Task No_lower_bound_is_audited_as_none()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(copiesFromResponse: CopiesFromResponse(Contracts.MigrationCopiesFromOutcome.Changed)), auditLog);

        await controller.ChangeCopiesFrom(MigrationCategoryIds.EventLog, new Contracts.MigrationCopiesFromRequest { CopiesFrom = null });

        Assert.That(auditLog.Operations.Single().Resource, Is.EqualTo("migration:copies-from:EventLog=none"));
    }

    [TestCase(Contracts.MigrationCopiesFromOutcome.InvalidCopiesFrom, 400)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.NoSuchCategory, 404)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.CopyFinished, 409)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.CopyCancelling, 409)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.CategoryNotStarted, 409)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.CategoryAbandoned, 409)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.CategoryFailed, 409)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.CopyStillStopping, 409)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.CheckpointConflict, 409)]
    [TestCase(Contracts.MigrationCopiesFromOutcome.NotSupported, 501)]
    public async Task A_refused_date_change_answers_its_status_and_is_audited_as_a_failure(Contracts.MigrationCopiesFromOutcome outcome, int statusCode)
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(copiesFromResponse: CopiesFromResponse(outcome)), auditLog);

        var result = await controller.ChangeCopiesFrom(MigrationCategoryIds.EventLog, new Contracts.MigrationCopiesFromRequest { CopiesFrom = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<ObjectResult>().With.Property(nameof(ObjectResult.StatusCode)).EqualTo(statusCode));
            Assert.That(((ObjectResult)result).Value, Is.InstanceOf<Contracts.MigrationCopiesFromResponse>().With.Property(nameof(Contracts.MigrationCopiesFromResponse.Outcome)).EqualTo(outcome));
            Assert.That(auditLog.Operations.Single().Success, Is.False, "a refused change wrote nothing, and the trail must say so");
            Assert.That(auditLog.Operations.Single().Resource, Is.EqualTo("migration:copies-from:EventLog=2026-10-01T00:00:00.0000000Z"));
        }
    }

    [Test]
    public void A_date_change_that_throws_is_audited_as_a_failure()
    {
        var auditLog = new RecordingMessageActionAuditLog();
        var controller = Controller(new ScriptedMigrationApi(failure: new InvalidOperationException("The database went away.")), auditLog);

        Assert.That(async () => await controller.ChangeCopiesFrom(MigrationCategoryIds.EventLog, new Contracts.MigrationCopiesFromRequest { CopiesFrom = null }), Throws.InvalidOperationException);
        Assert.That(auditLog.Operations.Single().Success, Is.False);
    }

    static MigrationController Controller(IMigrationApi api, IMessageActionAuditLog auditLog) =>
        new(api, new OpenIdConnectSettings(Settings.SettingsRootNamespace, validateConfiguration: false), new FixedUser(), auditLog)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    static Task<IActionResult> Invoke(MigrationController controller, string action) => action switch
    {
        "pause" => controller.Pause(MigrationCategoryIds.EventLog),
        "resume" => controller.Resume(MigrationCategoryIds.EventLog),
        "retry" => controller.Retry(MigrationCategoryIds.EventLog),
        "abandon" => controller.Abandon(MigrationCategoryIds.EventLog),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "No such action.")
    };

    static Contracts.MigrationActionResponse Response(Contracts.MigrationActionOutcome outcome) => new()
    {
        Outcome = outcome,
        Reason = outcome == Contracts.MigrationActionOutcome.Accepted ? null : "Refused for the test.",
        Status = outcome == Contracts.MigrationActionOutcome.NotSupported ? null : EmptyStatus
    };

    static Contracts.MigrationCopiesFromResponse CopiesFromResponse(Contracts.MigrationCopiesFromOutcome outcome) => new()
    {
        Outcome = outcome,
        Reason = outcome is Contracts.MigrationCopiesFromOutcome.Changed or Contracts.MigrationCopiesFromOutcome.Unchanged ? null : "Refused for the test.",
        Status = outcome == Contracts.MigrationCopiesFromOutcome.NotSupported ? null : EmptyStatus
    };

    static Contracts.MigrationStatus EmptyStatus =>
        MigrationStatusProjection.Build([], null, null, new MigrationCopierSnapshot(MigrationCopierRunState.Idle, null, null, null, null), [], _ => null, DateTime.UnixEpoch, includeErrors: true);

    sealed class ScriptedMigrationApi(Contracts.MigrationActionResponse? response = null, Exception? failure = null, Contracts.MigrationCopiesFromResponse? copiesFromResponse = null) : IMigrationApi
    {
        public List<(string CategoryId, DateTime? CopiesFrom)> CopiesFromRequests { get; } = [];

        public List<(string CategoryId, DateTime? CopiesFrom)> StartRequests { get; } = [];

        public List<(string Action, string? CategoryId)> Actions { get; } = [];

        public Task<Contracts.MigrationCopiesFromResponse> ChangeCopiesFrom(string categoryId, DateTime? copiesFrom, CancellationToken cancellationToken = default)
        {
            CopiesFromRequests.Add((categoryId, copiesFrom));
            return failure is null ? Task.FromResult(copiesFromResponse!) : Task.FromException<Contracts.MigrationCopiesFromResponse>(failure);
        }

        public Task<Contracts.MigrationStatus> GetStatus(bool includeErrors, CancellationToken cancellationToken = default) => Task.FromResult(EmptyStatus);

        public Task<Contracts.MigrationActionResponse> Start(string categoryId, DateTime? copiesFrom, CancellationToken cancellationToken = default)
        {
            StartRequests.Add((categoryId, copiesFrom));
            return Answer("start", categoryId);
        }

        public Task<Contracts.MigrationActionResponse> Pause(string categoryId, CancellationToken cancellationToken = default) => Answer("pause", categoryId);

        public Task<Contracts.MigrationActionResponse> Resume(string categoryId, CancellationToken cancellationToken = default) => Answer("resume", categoryId);

        public Task<Contracts.MigrationActionResponse> Retry(string categoryId, CancellationToken cancellationToken = default) => Answer("retry", categoryId);

        public Task<Contracts.MigrationActionResponse> Abandon(string categoryId, CancellationToken cancellationToken = default) => Answer("abandon", categoryId);

        public Task<Contracts.MigrationActionResponse> Cancel(CancellationToken cancellationToken = default) => Answer("cancel", null);

        public Task<Contracts.MigrationActionResponse> Acknowledge(CancellationToken cancellationToken = default) => Answer("acknowledge", null);

        Task<Contracts.MigrationActionResponse> Answer(string action, string? categoryId)
        {
            Actions.Add((action, categoryId));
            return failure is null ? Task.FromResult(response!) : Task.FromException<Contracts.MigrationActionResponse>(failure);
        }
    }

    sealed class FixedUser : ICurrentUserAccessor
    {
        public AuditUser Resolve(ClaimsPrincipal? principal) => Operator;
    }
}
