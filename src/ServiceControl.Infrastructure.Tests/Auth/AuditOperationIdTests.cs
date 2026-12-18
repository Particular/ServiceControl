#nullable enable
namespace ServiceControl.Infrastructure.Tests.Auth;

using NUnit.Framework;
using ServiceControl.Infrastructure.Auth;

[TestFixture]
public class AuditOperationIdTests
{
    [Test]
    public void The_trace_identifier_is_the_operation_id() => Assert.That(AuditOperationId.For("0HN1:00000001"), Is.EqualTo("0HN1:00000001"));

    [TestCase(null)]
    [TestCase("")]
    public void Without_a_trace_identifier_each_operation_gets_its_own_id(string? traceIdentifier)
    {
        var first = AuditOperationId.For(traceIdentifier);

        Assert.That(first, Is.Not.Empty.And.Not.EqualTo(AuditOperationId.For(traceIdentifier)));
    }
}
