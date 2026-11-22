namespace ServiceControl.UnitTests.Infrastructure.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Infrastructure.Api;

/// <summary>
/// Audit instances whose answers are scripted per instance API root and request target.
/// </summary>
class FakeAuditInstances(params (string ApiRoot, Func<string, FakeAuditInstances.Answer> Respond)[] instances) : IAuditInstances
{
    public Task<AuditInstanceResponse[]> Get(string target, CancellationToken cancellationToken = default) =>
        Task.FromResult(instances.Select(instance => Response(new Uri(instance.ApiRoot), instance.Respond(target))).ToArray());

    static AuditInstanceResponse Response(Uri apiRoot, Answer answer) =>
        new(apiRoot, answer.Status, answer.Failure, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), Encoding.UTF8.GetBytes(answer.Body));

    public sealed record Answer(int Status, string Body = "", AuditInstanceFailure? Failure = null)
    {
        public static Answer Json(string body) => new(200, body);

        public static Answer WithStatus(int status) => new(status, Failure: status switch
        {
            504 => AuditInstanceFailure.Timeout,
            >= 500 and not 501 => AuditInstanceFailure.Error,
            _ => null
        });

        public static Answer Unreachable() => new(0, Failure: AuditInstanceFailure.Unavailable);
    }
}
