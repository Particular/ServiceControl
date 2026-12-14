namespace ServiceControl.TimeoutManagement.Api;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using ServiceControl.Infrastructure;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.TimeoutManagement.Commands;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Protocol;

/// <summary>The timeout API, shared contracts sections 4 and 4.1. Listed routes need <c>timeouts:view</c> and actions need <c>timeouts:manage</c>.</summary>
[ApiController]
[Route("api")]
public class TimeoutsController(
    ITimeoutManagementStore store,
    IFailedTimeoutLookup failedLookup,
    TimeoutCommandService commands,
    TimeoutManagementSettings settings,
    TimeProvider timeProvider,
    OpenIdConnectSettings oidcSettings,
    ICurrentUserAccessor userAccessor,
    IMessageActionAuditLog auditLog) : ControllerBase
{
    const int MaxPerPage = 200;

    [Authorize(Policy = Permissions.TimeoutsView)]
    [HttpGet]
    [Route("timeouts")]
    public async Task<IActionResult> List(
        [FromQuery] string? status,
        [FromQuery] string? endpoint,
        [FromQuery] string? sagaType,
        [FromQuery] string? timeoutType,
        [FromQuery] string? sort,
        [FromQuery] int page = 1,
        [FromQuery] int perPage = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseStatus(status, out var statusFilter))
        {
            return BadRequest(new ConflictModel("invalidStatus", null, "status is one of pending, overdue, failed and all."));
        }

        if (!TryParseSort(sort, out var sortField, out var descending))
        {
            return BadRequest(new ConflictModel("invalidSort", null, "sort is one of dueUtc, -dueUtc, lastChangedUtc and -lastChangedUtc."));
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var failed = await failedLookup.GetFailedTimeouts(cancellationToken);

        var result = await store.List(new TimeoutListQuery
        {
            Status = statusFilter,
            Endpoint = endpoint,
            SagaType = sagaType,
            TimeoutType = timeoutType,
            Sort = sortField,
            Descending = descending,
            Page = Math.Max(page, 1),
            PerPage = Math.Clamp(perPage, 1, MaxPerPage),
            NowUtc = now,
            OverdueGracePeriod = settings.OverdueGracePeriod,
            FailedTimeoutIds = [.. failed.Keys]
        }, cancellationToken);

        var protocols = new Dictionary<string, EndpointProtocolInfo?>();
        var items = new List<TimeoutItemModel>();
        foreach (var summary in result.Items)
        {
            items.Add(await Map(summary, now, failed, protocols, cancellationToken));
        }

        Response.Headers["Total-Count"] = result.TotalCount.ToString(CultureInfo.InvariantCulture);
        return Ok(items);
    }

    [Authorize(Policy = Permissions.TimeoutsView)]
    [HttpGet]
    [Route("timeouts/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var details = await store.Get(id, settings.OverdueGracePeriod, now, cancellationToken);
        if (details is null)
        {
            return NotFound();
        }

        var failed = await failedLookup.GetFailedTimeouts(cancellationToken);
        var protocols = new Dictionary<string, EndpointProtocolInfo?>();
        var item = await Map(details.Summary, now, failed, protocols, cancellationToken);
        var protocol = protocols[details.Summary.EndpointName];

        return Ok(new TimeoutDetailsModel
        {
            TimeoutId = item.TimeoutId,
            Version = item.Version,
            Status = item.Status,
            EndpointName = item.EndpointName,
            SagaType = item.SagaType,
            SagaId = item.SagaId,
            TimeoutType = item.TimeoutType,
            DueUtc = item.DueUtc,
            RequestedUtc = item.RequestedUtc,
            LastChangedUtc = item.LastChangedUtc,
            CanManage = item.CanManage,
            CannotManageReason = item.CannotManageReason,
            PendingOperation = item.PendingOperation,
            FailedMessageId = item.FailedMessageId,
            Payload = details.Payload is null ? null : new PayloadModel(details.Payload.ContentType, details.Payload.Bytes),
            CorrelationValue = details.CorrelationValue,
            ControlQueue = details.Summary.ControlQueue,
            EndpointProtocol = protocol is null ? null : new ProtocolVersion(protocol.Major, protocol.Minor).ToString()
        });
    }

    [Authorize(Policy = Permissions.TimeoutsView)]
    [HttpGet]
    [Route("timeouts/{id}/history")]
    public async Task<IActionResult> History(string id, CancellationToken cancellationToken = default)
    {
        var history = await store.GetHistory(id, cancellationToken);
        return history is null
            ? NotFound()
            : Ok(history.Select(h => new HistoryEntryModel(EventTypeName(h.EventType), h.Version, h.SentUtc, h.DueUtc, h.OperationId, h.Reason)).ToList());
    }

    [Authorize(Policy = Permissions.TimeoutsView)]
    [HttpGet]
    [Route("timeouts/groups")]
    public async Task<IActionResult> Groups([FromQuery] string? by, CancellationToken cancellationToken = default)
    {
        TimeoutGroupBy groupBy;
        switch (by ?? "endpoint")
        {
            case "endpoint":
                groupBy = TimeoutGroupBy.Endpoint;
                break;
            case "sagaType":
                groupBy = TimeoutGroupBy.SagaType;
                break;
            default:
                return BadRequest(new ConflictModel("invalidGroup", null, "by is endpoint or sagaType."));
        }

        var groups = await store.GetGroups(groupBy, timeProvider.GetUtcNow().UtcDateTime, settings.OverdueGracePeriod, cancellationToken);
        return Ok(groups.Select(g => new GroupModel(g.Key, g.Total)).ToList());
    }

    [Authorize(Policy = Permissions.TimeoutsView)]
    [HttpGet]
    [Route("timeouts/operations/{operationId}")]
    public async Task<IActionResult> Operation(string operationId, CancellationToken cancellationToken = default)
    {
        var operation = await store.GetOperation(operationId, cancellationToken);
        return operation is null
            ? NotFound()
            : Ok(new OperationModel(operation.Status switch
            {
                TimeoutOperationStatus.Pending => "pending",
                TimeoutOperationStatus.Succeeded => "succeeded",
                TimeoutOperationStatus.Rejected => "rejected",
                _ => throw new InvalidOperationException($"Unknown status {operation.Status}.")
            }, operation.Reason));
    }

    [Authorize(Policy = Permissions.TimeoutsManage)]
    [HttpPost]
    [Route("timeouts/{id}/reschedule")]
    public Task<IActionResult> Reschedule(string id, [FromBody] RescheduleBody body, CancellationToken cancellationToken = default) =>
        Audited(MessageActionKind.Edit, RescheduleResource(id, body), async ct =>
        {
            if (body.ExpectedVersion is null || body.DueUtc is null)
            {
                return BadRequest(new ConflictModel("invalidRequest", null, "expectedVersion and dueUtc are required."));
            }

            var payload = body.Payload is null ? null : new TimeoutPayload(body.Payload.ContentType, body.Payload.Bytes);
            return ToResponse(await commands.Reschedule(id, new RescheduleRequest(body.ExpectedVersion.Value, body.DueUtc.Value.UtcDateTime, payload), ct));
        }, cancellationToken);

    [Authorize(Policy = Permissions.TimeoutsManage)]
    [HttpPost]
    [Route("timeouts/{id}/cancel")]
    public Task<IActionResult> Cancel(string id, [FromBody] VersionBody body, CancellationToken cancellationToken = default) =>
        Audited(MessageActionKind.Delete, $"timeouts:cancel:{id}", async ct =>
            body.ExpectedVersion is null ? MissingVersion() : ToResponse(await commands.Cancel(id, body.ExpectedVersion.Value, ct)), cancellationToken);

    [Authorize(Policy = Permissions.TimeoutsManage)]
    [HttpPost]
    [Route("timeouts/{id}/trigger")]
    public Task<IActionResult> Trigger(string id, [FromBody] VersionBody body, CancellationToken cancellationToken = default) =>
        Audited(MessageActionKind.Edit, $"timeouts:trigger:{id}", async ct =>
            body.ExpectedVersion is null ? MissingVersion() : ToResponse(await commands.Trigger(id, body.ExpectedVersion.Value, ct)), cancellationToken);

    [Authorize(Policy = Permissions.TimeoutsManage)]
    [HttpPost]
    [Route("timeouts/{id}/forget")]
    public Task<IActionResult> Forget(string id, [FromBody] VersionBody body, CancellationToken cancellationToken = default) =>
        Audited(MessageActionKind.Delete, $"timeouts:forget:{id}", async ct =>
        {
            if (body.ExpectedVersion is not { } expectedVersion)
            {
                return MissingVersion();
            }

            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (await store.Forget(id, expectedVersion, now, ct))
            {
                return NoContent();
            }

            var current = await store.Get(id, settings.OverdueGracePeriod, now, ct);
            if (current is null)
            {
                return NotFound();
            }

            var storedVersion = current.Summary.Version;
            return storedVersion == expectedVersion && current.Summary.State == TimeoutState.Forgotten
                ? NoContent()
                : Conflict(new ConflictModel("versionMismatch", storedVersion, $"The stored version is {storedVersion}."));
        }, cancellationToken);

    // Logged directly rather than through AuditedOperation, which records every result that does not throw as a success, so a 409 would read as one.
    async Task<IActionResult> Audited(MessageActionKind kind, string resource, Func<CancellationToken, Task<IActionResult>> action, CancellationToken cancellationToken)
    {
        var user = userAccessor.Resolve(User);
        var success = false;

        try
        {
            var result = await action(cancellationToken);
            success = result is IStatusCodeActionResult { StatusCode: >= 200 and < 300 };
            return result;
        }
        finally
        {
            auditLog.Operation(user, kind, Permissions.TimeoutsManage, MessageActionScope.Single, resource, null, AuditOperationId(), success);
        }
    }

    // The same operation id as the other audited actions: the request's TraceIdentifier, which is also the RequestId on its log lines.
    string AuditOperationId()
    {
        var traceIdentifier = HttpContext?.TraceIdentifier;
        return string.IsNullOrEmpty(traceIdentifier) ? Guid.NewGuid().ToString("N") : traceIdentifier;
    }

    static string RescheduleResource(string id, RescheduleBody body) =>
        body.DueUtc is { } due ? $"timeouts:reschedule:{id}={due.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}" : $"timeouts:reschedule:{id}";

    IActionResult MissingVersion() => BadRequest(new ConflictModel("invalidRequest", null, "expectedVersion is required."));

    IActionResult ToResponse(CommandResult result) => result.Outcome switch
    {
        CommandOutcome.Accepted => Accepted(new AcceptedModel(result.OperationId!)),
        CommandOutcome.NotFound => NotFound(),
        CommandOutcome.VersionMismatch => Conflict(new ConflictModel("versionMismatch", result.StoredVersion, $"The stored version is {result.StoredVersion}.")),
        CommandOutcome.NotPending => Conflict(new ConflictModel("notPending", result.StoredVersion, "The timeout is not pending.")),
        CommandOutcome.OperationPending => Conflict(new ConflictModel("operationPending", result.StoredVersion, "Another request for this timeout is waiting for the endpoint.")),
        CommandOutcome.EndpointProtocolUnknown or CommandOutcome.ProtocolUnsupported =>
            UnprocessableEntity(new ConflictModel(result.Outcome == CommandOutcome.ProtocolUnsupported ? "endpointProtocolUnsupported" : "endpointProtocolUnknown", null, result.Detail ?? string.Empty)),
        CommandOutcome.ControlCommandsUnsupported => UnprocessableEntity(new ConflictModel("controlCommandsUnsupported", null, result.Detail ?? string.Empty)),
        CommandOutcome.NotAvailable => StatusCode(StatusCodes.Status503ServiceUnavailable, new ConflictModel("notAvailable", null, result.Detail ?? string.Empty)),
        _ => throw new InvalidOperationException($"Unknown outcome {result.Outcome}.")
    };

    async Task<TimeoutItemModel> Map(TimeoutSummary s, DateTime now, IReadOnlyDictionary<string, string?> failed, Dictionary<string, EndpointProtocolInfo?> protocols, CancellationToken cancellationToken)
    {
        if (!protocols.TryGetValue(s.EndpointName, out var protocol))
        {
            protocol = await store.GetEndpointProtocol(s.EndpointName, cancellationToken);
            protocols[s.EndpointName] = protocol;
        }

        var isFailed = s.State == TimeoutState.Pending && failed.ContainsKey(s.TimeoutId);
        var status = s.State switch
        {
            TimeoutState.Pending when isFailed => "failed",
            TimeoutState.Pending when s.DueUtc < now - settings.OverdueGracePeriod => "overdue",
            TimeoutState.Pending => "pending",
            TimeoutState.Canceled => "canceled",
            TimeoutState.Triggered => "triggered",
            TimeoutState.SagaCompleted => "sagaCompleted",
            TimeoutState.Forgotten => "forgotten",
            _ => throw new InvalidOperationException($"Unknown state {s.State}.")
        };

        var reason = CannotManage(s, protocol);

        return new TimeoutItemModel
        {
            TimeoutId = s.TimeoutId,
            Version = s.Version,
            Status = status,
            EndpointName = s.EndpointName,
            SagaType = s.SagaType,
            SagaId = s.SagaId,
            TimeoutType = s.TimeoutType,
            DueUtc = s.DueUtc,
            RequestedUtc = s.RequestedUtc,
            LastChangedUtc = s.LastChangedUtc,
            CanManage = reason is null,
            CannotManageReason = reason,
            PendingOperation = s.PendingOperation is null ? null : new PendingOperationModel(s.PendingOperation.OperationId, KindName(s.PendingOperation.Kind), s.PendingOperation.CreatedUtc),
            FailedMessageId = isFailed ? failed[s.TimeoutId] : null
        };
    }

    string? CannotManage(TimeoutSummary s, EndpointProtocolInfo? protocol)
    {
        if (!EffectivePermissions.ForUser(User, oidcSettings).Contains(Permissions.TimeoutsManage))
        {
            return "You do not have permission to change timeouts";
        }

        if (s.State != TimeoutState.Pending)
        {
            return "The timeout is not pending";
        }

        if (s.PendingOperation is not null)
        {
            return "Another change to this timeout is waiting for the endpoint";
        }

        if (!s.ControlCommands || protocol is { ControlCommands: false })
        {
            return ManageReasons.ControlCommandsUnsupported;
        }

        if (string.IsNullOrEmpty(s.ControlQueue))
        {
            return "The endpoint did not report a control queue";
        }

        if (protocol is null)
        {
            return "ServiceControl has not seen which protocol version the endpoint speaks";
        }

        return ProtocolFeature.Reschedule.IsSupportedBy(new ProtocolVersion(protocol.Major, protocol.Minor)) ? null : "The endpoint's protocol version does not support remote changes. Upgrade the endpoint";
    }

    static string KindName(TimeoutOperationKind kind) => kind switch
    {
        TimeoutOperationKind.Reschedule => "reschedule",
        TimeoutOperationKind.Cancel => "cancel",
        TimeoutOperationKind.Trigger => "trigger",
        _ => throw new InvalidOperationException($"Unknown kind {kind}.")
    };

    internal static string EventTypeName(TimeoutEventType type) => type switch
    {
        TimeoutEventType.Requested => "requested",
        TimeoutEventType.Rescheduled => "rescheduled",
        TimeoutEventType.Canceled => "canceled",
        TimeoutEventType.Triggered => "triggered",
        TimeoutEventType.ChangeRejected => "changeRejected",
        TimeoutEventType.SagaCompleted => "sagaCompleted",
        TimeoutEventType.EndpointStarted => "endpointStarted",
        _ => throw new InvalidOperationException($"Unknown event type {type}.")
    };

    internal static bool TryParseStatus(string? value, out TimeoutStatusFilter status)
    {
        status = TimeoutStatusFilter.All;
        switch (value)
        {
            case null or "" or "all":
                return true;
            case "pending":
                status = TimeoutStatusFilter.Pending;
                return true;
            case "overdue":
                status = TimeoutStatusFilter.Overdue;
                return true;
            case "failed":
                status = TimeoutStatusFilter.Failed;
                return true;
            default:
                return false;
        }
    }

    internal static bool TryParseSort(string? value, out TimeoutSortField field, out bool descending)
    {
        field = TimeoutSortField.Due;
        descending = false;
        switch (value)
        {
            case null or "" or "dueUtc":
                return true;
            case "-dueUtc":
                descending = true;
                return true;
            case "lastChangedUtc":
                field = TimeoutSortField.LastChanged;
                return true;
            case "-lastChangedUtc":
                field = TimeoutSortField.LastChanged;
                descending = true;
                return true;
            default:
                return false;
        }
    }
}
