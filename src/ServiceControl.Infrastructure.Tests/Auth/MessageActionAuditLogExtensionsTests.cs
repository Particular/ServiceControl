#nullable enable
namespace ServiceControl.Infrastructure.Tests.Auth;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Infrastructure.Auth;

[TestFixture]
public class MessageActionAuditLogExtensionsTests
{
    static readonly AuditUser Operator = new("sub-1", "operator");

    [TestCase(202, true)]
    [TestCase(409, false)]
    public async Task The_result_decides_the_outcome(int status, bool expectedSuccess)
    {
        var auditLog = new RecordingAuditLog();

        var result = await auditLog.AuditedOperation(Operator, MessageActionKind.Edit, "permission", MessageActionScope.Single, "resource", null, "op-1",
            _ => Task.FromResult(status), s => s is >= 200 and < 300);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(status));
            Assert.That(auditLog.Outcomes, Is.EqualTo(new[] { ("resource", "op-1", expectedSuccess) }));
        }
    }

    [Test]
    public void A_throwing_action_is_audited_as_a_failure_and_rethrown()
    {
        var auditLog = new RecordingAuditLog();
        var checkedResult = false;

        Assert.ThrowsAsync<InvalidOperationException>(() => auditLog.AuditedOperation<int>(Operator, MessageActionKind.Edit, "permission", MessageActionScope.Single, "resource", null, "op-1",
            _ => throw new InvalidOperationException(), _ => checkedResult = true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(auditLog.Outcomes, Is.EqualTo(new[] { ("resource", "op-1", false) }));
            Assert.That(checkedResult, Is.False);
        }
    }

    [Test]
    public void A_cancelled_action_is_audited_as_a_failure()
    {
        var auditLog = new RecordingAuditLog();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.CatchAsync<OperationCanceledException>(() => auditLog.AuditedOperation(Operator, MessageActionKind.Edit, "permission", MessageActionScope.Single, "resource", null, "op-1",
            async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 202;
            }, _ => true, cancellation.Token));

        Assert.That(auditLog.Outcomes, Is.EqualTo(new[] { ("resource", "op-1", false) }));
    }

    sealed class RecordingAuditLog : IMessageActionAuditLog
    {
        public List<(string? Resource, string OperationId, bool Success)> Outcomes { get; } = [];

        public void Operation(AuditUser user, MessageActionKind kind, string permission, MessageActionScope scope, string? resource, int? count, string operationId, bool success = true) =>
            Outcomes.Add((resource, operationId, success));

        public void MessageAction(AuditUser user, MessageActionKind kind, string permission, MessageActionScope scope, string messageId, string operationId, bool success = true) =>
            throw new NotSupportedException();
    }
}
