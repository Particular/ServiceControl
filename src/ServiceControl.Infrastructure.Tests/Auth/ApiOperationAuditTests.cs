#nullable enable
namespace ServiceControl.Infrastructure.Tests.Auth;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Infrastructure.Auth;

[TestFixture]
public class ApiOperationAuditTests
{
    sealed class RecordingAuditLog : IMessageActionAuditLog
    {
        public List<bool> Outcomes { get; } = [];

        public void Operation(AuditUser user, MessageActionKind kind, string permission, MessageActionScope scope, string? resource, int? count, string operationId, bool success = true) =>
            Outcomes.Add(success);

        public void MessageAction(AuditUser user, MessageActionKind kind, string permission, MessageActionScope scope, string messageId, string operationId, bool success = true) =>
            throw new NotSupportedException();
    }

    static Task<int> Run(RecordingAuditLog log, Func<CancellationToken, Task<int>> action, CancellationToken cancellationToken) =>
        log.ApiOperation(AuditUser.Anonymous, MessageActionKind.Edit, "p", MessageActionScope.Single, "r", null, "op", action, status => status is >= 200 and < 300, cancellationToken);

    [Test]
    public async Task Records_success_when_result_is_accepted()
    {
        var log = new RecordingAuditLog();

        var result = await Run(log, _ => Task.FromResult(202), CancellationToken.None);

        Assert.That(result, Is.EqualTo(202));
        Assert.That(log.Outcomes, Is.EqualTo(new[] { true }));
    }

    [Test]
    public async Task Records_failure_when_result_is_rejected_without_throwing()
    {
        var log = new RecordingAuditLog();

        var result = await Run(log, _ => Task.FromResult(409), CancellationToken.None);

        Assert.That(result, Is.EqualTo(409));
        Assert.That(log.Outcomes, Is.EqualTo(new[] { false }));
    }

    [Test]
    public void Records_failure_and_rethrows_when_action_throws()
    {
        var log = new RecordingAuditLog();

        Assert.ThrowsAsync<InvalidOperationException>(() => Run(log, _ => throw new InvalidOperationException(), CancellationToken.None));
        Assert.That(log.Outcomes, Is.EqualTo(new[] { false }));
    }
}
