#nullable enable
namespace ServiceControl.Migration.Api;

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using ServiceControl.Api;
using ServiceControl.Api.Contracts;
using ServiceControl.Infrastructure;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.Infrastructure.WebApi;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// The migration routes of the main instance. The status answers 200 on every primary, with phase none where no
/// checkpoint row exists, because ServicePulse polls it from the dashboard on RavenDB primaries too. The actions on a
/// category, the cancel and the acknowledge of the whole copy and the copies-from date change need the manage permission, which is also what
/// lets a caller read error text.
/// </summary>
[ApiController]
[Route("api")]
public class MigrationController(IMigrationApi migrationApi, OpenIdConnectSettings oidcSettings, ICurrentUserAccessor userAccessor, IMessageActionAuditLog auditLog) : ControllerBase
{
    [Authorize(Policy = Permissions.ErrorMigrationView)]
    [Route("migration")]
    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken cancellationToken = default)
    {
        var errorsVisible = EffectivePermissions.ForUser(User, oidcSettings).Contains(Permissions.ErrorMigrationManage);
        var status = await migrationApi.GetStatus(errorsVisible, cancellationToken);
        Response.WithEtag(MigrationStatusVersion.Of(status, errorsVisible));
        return Ok(status);
    }

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/categories/{categoryId:required:minlength(1)}/start")]
    [HttpPost]
    public Task<IActionResult> Start(string categoryId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] MigrationStartRequest? request, CancellationToken cancellationToken = default) =>
        Audited(DateResource("start", categoryId, request?.CopiesFrom, "default"), MessageActionScope.Single, token => migrationApi.Start(categoryId, request?.CopiesFrom, token), cancellationToken);

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/categories/{categoryId:required:minlength(1)}/pause")]
    [HttpPost]
    public Task<IActionResult> Pause(string categoryId, CancellationToken cancellationToken = default) =>
        Audited($"migration:pause:{categoryId}", MessageActionScope.Single, token => migrationApi.Pause(categoryId, token), cancellationToken);

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/categories/{categoryId:required:minlength(1)}/resume")]
    [HttpPost]
    public Task<IActionResult> Resume(string categoryId, CancellationToken cancellationToken = default) =>
        Audited($"migration:resume:{categoryId}", MessageActionScope.Single, token => migrationApi.Resume(categoryId, token), cancellationToken);

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/categories/{categoryId:required:minlength(1)}/retry")]
    [HttpPost]
    public Task<IActionResult> Retry(string categoryId, CancellationToken cancellationToken = default) =>
        Audited($"migration:retry:{categoryId}", MessageActionScope.Single, token => migrationApi.Retry(categoryId, token), cancellationToken);

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/categories/{categoryId:required:minlength(1)}/abandon")]
    [HttpPost]
    public Task<IActionResult> Abandon(string categoryId, CancellationToken cancellationToken = default) =>
        Audited($"migration:abandon:{categoryId}", MessageActionScope.Single, token => migrationApi.Abandon(categoryId, token), cancellationToken);

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/cancel")]
    [HttpPost]
    public Task<IActionResult> Cancel(CancellationToken cancellationToken = default) =>
        Audited("migration:cancel", MessageActionScope.All, migrationApi.Cancel, cancellationToken);

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/acknowledge")]
    [HttpPost]
    public Task<IActionResult> Acknowledge(CancellationToken cancellationToken = default) =>
        Audited("migration:acknowledge", MessageActionScope.All, migrationApi.Acknowledge, cancellationToken);

    [Authorize(Policy = Permissions.ErrorMigrationManage)]
    [Route("migration/categories/{categoryId:required:minlength(1)}/copies-from")]
    [HttpPut]
    public async Task<IActionResult> ChangeCopiesFrom(string categoryId, [FromBody] MigrationCopiesFromRequest request, CancellationToken cancellationToken = default)
    {
        var user = userAccessor.Resolve(User);
        var operationId = this.AuditOperationId();
        var success = false;

        try
        {
            var response = await migrationApi.ChangeCopiesFrom(categoryId, request.CopiesFrom, cancellationToken);
            success = response.Outcome is MigrationCopiesFromOutcome.Changed or MigrationCopiesFromOutcome.Unchanged;
            return ToActionResult(response);
        }
        finally
        {
            auditLog.Operation(user, MessageActionKind.Edit, Permissions.ErrorMigrationManage, MessageActionScope.Single, DateResource("copies-from", categoryId, request.CopiesFrom, "none"), null, operationId, success);
        }
    }

    // The value the API validated and stored, not the bound value: an offset binds as local time and would print the server's zone and fractional seconds.
    static string DateResource(string action, string categoryId, DateTime? date, string absent)
    {
        var value = date switch
        {
            null => absent,
            { Kind: DateTimeKind.Unspecified } unspecified => unspecified.ToString("O", CultureInfo.InvariantCulture),
            _ => MigrationCopiesFromRules.Normalize(date)!.Value.ToString("O", CultureInfo.InvariantCulture)
        };

        return $"migration:{action}:{categoryId}={value}";
    }

    // Logged directly rather than through AuditedOperation, which records every result that does not throw as a success, so a 409 would read as one.
    async Task<IActionResult> Audited(string resource, MessageActionScope scope, Func<CancellationToken, Task<MigrationActionResponse>> action, CancellationToken cancellationToken)
    {
        var user = userAccessor.Resolve(User);
        var operationId = this.AuditOperationId();
        var success = false;

        try
        {
            var response = await action(cancellationToken);
            success = response.Outcome == MigrationActionOutcome.Accepted;
            return ToActionResult(response);
        }
        finally
        {
            auditLog.Operation(user, MessageActionKind.Edit, Permissions.ErrorMigrationManage, scope, resource, null, operationId, success);
        }
    }

    IActionResult ToActionResult(MigrationActionResponse response) => response.Outcome switch
    {
        MigrationActionOutcome.Accepted => Accepted(response),
        MigrationActionOutcome.InvalidCopiesFrom => BadRequest(response),
        MigrationActionOutcome.NoSuchCategory => NotFound(response),
        MigrationActionOutcome.NotAvailable or MigrationActionOutcome.CopyStillStopping or MigrationActionOutcome.CheckpointConflict => Conflict(response),
        MigrationActionOutcome.NotSupported => StatusCode(501, response),
        _ => throw new ArgumentOutOfRangeException(nameof(response), response.Outcome, "Unexpected migration action outcome.")
    };

    IActionResult ToActionResult(MigrationCopiesFromResponse response) => response.Outcome switch
    {
        MigrationCopiesFromOutcome.Changed or MigrationCopiesFromOutcome.Unchanged => Ok(response),
        MigrationCopiesFromOutcome.InvalidCopiesFrom => BadRequest(response),
        MigrationCopiesFromOutcome.NoSuchCategory => NotFound(response),
        MigrationCopiesFromOutcome.CopyFinished
            or MigrationCopiesFromOutcome.CopyCancelling
            or MigrationCopiesFromOutcome.CategoryNotStarted
            or MigrationCopiesFromOutcome.CategoryAbandoned
            or MigrationCopiesFromOutcome.CategoryFailed
            or MigrationCopiesFromOutcome.CopyStillStopping
            or MigrationCopiesFromOutcome.CheckpointConflict => Conflict(response),
        MigrationCopiesFromOutcome.NotSupported => StatusCode(501, response),
        _ => throw new ArgumentOutOfRangeException(nameof(response), response.Outcome, "Unexpected copies-from outcome.")
    };
}
