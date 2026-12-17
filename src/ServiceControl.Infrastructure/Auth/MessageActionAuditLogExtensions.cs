#nullable enable
namespace ServiceControl.Infrastructure.Auth;

using System;
using System.Threading;
using System.Threading.Tasks;

public static class MessageActionAuditLogExtensions
{
    /// <summary>
    /// Executes a message action and records the operation-level audit entry with the actual
    /// outcome: success when the action completed, failure when it threw (the exception is
    /// rethrown). Logging after the action keeps the trail truthful — an entry written before the
    /// send would claim success for an operation the transport may have rejected.
    /// </summary>
    public static async Task AuditedOperation(this IMessageActionAuditLog auditLog, AuditUser user,
        MessageActionKind kind, string permission, MessageActionScope scope, string? resource,
        int? count, string operationId, Func<CancellationToken, Task> action,
        CancellationToken cancellationToken = default)
    {
        var success = true;
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled operation did not complete, so it is recorded as a failure like any other.
            success = false;
            throw;
        }
        catch
        {
            success = false;
            throw;
        }
        finally
        {
            auditLog.Operation(user, kind, permission, scope, resource, count, operationId, success);
        }
    }

    /// <summary>
    /// Executes a message action and records the operation-level audit entry with the actual
    /// outcome: success when the action completed, failure when it threw (the exception is
    /// rethrown). Logging after the action keeps the trail truthful — an entry written before the
    /// send would claim success for an operation the transport may have rejected.
    /// </summary>
    public static async Task<T> AuditedOperation<T>(this IMessageActionAuditLog auditLog, AuditUser user,
        MessageActionKind kind, string permission, MessageActionScope scope, string? resource,
        int? count, string operationId, Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        var success = true;
        try
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A cancelled operation did not complete, so it is recorded as a failure like any other.
            success = false;
            throw;
        }
        catch
        {
            success = false;
            throw;
        }
        finally
        {
            auditLog.Operation(user, kind, permission, scope, resource, count, operationId, success);
        }
    }

    /// <summary>
    /// Executes an API action and records the operation-level audit entry. Unlike <see cref="AuditedOperation{T}"/>,
    /// which records every result that does not throw as a success, the outcome is decided by
    /// <paramref name="isSuccess"/> from the returned result, so a rejected request such as a 409 version
    /// conflict is recorded as a failure. A thrown exception, including cancellation, is also recorded as a
    /// failure and rethrown.
    /// </summary>
    public static async Task<T> ApiOperation<T>(this IMessageActionAuditLog auditLog, AuditUser user,
        MessageActionKind kind, string permission, MessageActionScope scope, string? resource,
        int? count, string operationId, Func<CancellationToken, Task<T>> action, Func<T, bool> isSuccess,
        CancellationToken cancellationToken = default)
    {
        var success = false;
        try
        {
            var result = await action(cancellationToken).ConfigureAwait(false);
            success = isSuccess(result);
            return result;
        }
        finally
        {
            auditLog.Operation(user, kind, permission, scope, resource, count, operationId, success);
        }
    }
}
