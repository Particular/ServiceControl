namespace ServiceControl.UnitTests.Infrastructure.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ServiceControl.Federation.Configuration;
using ServiceControl.Federation.Members;
using ServiceControl.Infrastructure.Api;

/// <summary>
/// Audit instances whose answers are scripted per instance URL and request target.
/// </summary>
class FakeAuditInstances(params (string Url, Func<string, FakeAuditInstances.Answer> Respond)[] instances) : IAuditInstances
{
    public Task<MemberResponse[]> Get(string target, CancellationToken cancellationToken = default) =>
        Task.FromResult(instances.Select(instance => Response(new Member(FederationSettings.AuditMember(instance.Url), isLead: false), instance.Respond(target))).ToArray());

    static MemberResponse Response(Member member, Answer answer) =>
        new(member, Surface.Audit, answer.Status, new Dictionary<string, string>(answer.Headers, StringComparer.OrdinalIgnoreCase), Encoding.UTF8.GetBytes(answer.Body), answer.Failure);

    public sealed record Answer(int Status, string Body = "", FailureReason? Failure = null)
    {
        public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

        public static Answer Json(string body) => new(200, body);

        public static Answer WithStatus(int status) => new(status, Failure: status is >= 500 and not 504 and not 501 ? FailureReason.Error : status == 504 ? FailureReason.Timeout : null);

        public static Answer Unreachable() => new(0, Failure: FailureReason.Unavailable);
    }
}
