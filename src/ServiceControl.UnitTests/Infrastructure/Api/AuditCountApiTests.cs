namespace ServiceControl.UnitTests.Infrastructure.Api;

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Infrastructure.Api;
using Answer = FakeAuditInstances.Answer;

[TestFixture]
class AuditCountApiTests
{
    [Test]
    public async Task The_counts_of_every_audit_instance_are_summed_per_day()
    {
        var api = new AuditCountApi(new FakeAuditInstances(
            ("http://audit-1:44444/api/", _ => Answer.Json("""[{ "utc_date": "2026-11-20T00:00:00Z", "count": 5 }, { "utc_date": "2026-11-21T00:00:00Z", "count": 1 }]""")),
            ("http://audit-2:44444/api/", _ => Answer.Json("""[{ "utc_date": "2026-11-20T00:00:00Z", "count": 2 }]"""))));

        var counts = await api.GetEndpointAuditCounts("Sales");

        Assert.That(counts.Select(c => (c.UtcDate.Day, c.Count)), Is.EqualTo(new[] { (20, 7L), (21, 1L) }));
    }

    [Test]
    public void Audit_counts_missing_an_instance_are_not_recorded_as_the_endpoint_throughput()
    {
        var api = new AuditCountApi(new FakeAuditInstances(
            ("http://audit-1:44444/api/", _ => Answer.Json("""[{ "utc_date": "2026-11-20T00:00:00Z", "count": 5 }]""")),
            ("http://audit-2:44444/api/", _ => Answer.WithStatus(504))));

        var exception = Assert.CatchAsync<TimeoutException>(() => api.GetEndpointAuditCounts("Sales"));

        Assert.That(exception.Message, Does.Contain("http://audit-2:44444/api/"), "a partial sum recorded as the day's throughput would under-count the license usage for good");
    }

    [Test]
    public void An_unreachable_audit_instance_fails_the_collection()
    {
        var api = new AuditCountApi(new FakeAuditInstances(("http://audit-1:44444/api/", _ => Answer.Unreachable())));

        Assert.CatchAsync<InvalidOperationException>(() => api.GetEndpointAuditCounts("Sales"));
    }

    [Test]
    public async Task The_endpoint_name_is_escaped_in_the_request()
    {
        string requested = null;
        var api = new AuditCountApi(new FakeAuditInstances(("http://audit-1:44444/api/", Record)));

        await api.GetEndpointAuditCounts("Sales Endpoint");

        Assert.That(requested, Is.EqualTo("endpoints/Sales%20Endpoint/audit-count"));

        Answer Record(string target)
        {
            requested = target;
            return Answer.Json("[]");
        }
    }
}
