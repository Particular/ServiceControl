#nullable enable
namespace ServiceControl.TimeoutManagement.Tests;

using System.Collections.Generic;
using System.Security.Claims;
using ServiceControl.Infrastructure.Auth;

sealed class RecordingMessageActionAuditLog : IMessageActionAuditLog
{
    public List<OperationEntry> Operations { get; } = [];

    public void Operation(AuditUser user, MessageActionKind kind, string permission, MessageActionScope scope, string? resource, int? count, string operationId, bool success = true) =>
        Operations.Add(new OperationEntry(user, kind, permission, scope, resource, count, operationId, success));

    public void MessageAction(AuditUser user, MessageActionKind kind, string permission, MessageActionScope scope, string messageId, string operationId, bool success = true) { }

    public sealed record OperationEntry(AuditUser User, MessageActionKind Kind, string Permission, MessageActionScope Scope, string? Resource, int? Count, string OperationId, bool Success);
}

sealed class StubCurrentUserAccessor(AuditUser user) : ICurrentUserAccessor
{
    public AuditUser Resolve(ClaimsPrincipal? principal) => user;
}
