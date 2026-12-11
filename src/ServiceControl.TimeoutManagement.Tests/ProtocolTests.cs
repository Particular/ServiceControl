namespace ServiceControl.TimeoutManagement.Tests;

using NUnit.Framework;
using ServiceControl.TimeoutManagement.Protocol;

[TestFixture]
class ProtocolTests
{
    [TestCase("saga-timeouts/1.0", "saga-timeouts", 1, 0)]
    [TestCase("saga-timeouts/1.12", "saga-timeouts", 1, 12)]
    [TestCase("other/2.1", "other", 2, 1)]
    public void Parses_a_protocol_header(string header, string name, int major, int minor)
    {
        Assert.That(SagaTimeoutsProtocol.TryParse(header, out var parsedName, out var version), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(parsedName, Is.EqualTo(name));
            Assert.That(version, Is.EqualTo(new ProtocolVersion(major, minor)));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("saga-timeouts")]
    [TestCase("saga-timeouts/")]
    [TestCase("/1.0")]
    [TestCase("saga-timeouts/1")]
    [TestCase("saga-timeouts/1.x")]
    [TestCase("saga-timeouts/-1.0")]
    [TestCase("saga-timeouts/1.0.1")]
    public void Rejects_a_malformed_protocol_header(string header) =>
        Assert.That(SagaTimeoutsProtocol.TryParse(header, out _, out _), Is.False);

    [Test]
    public void Versions_order_by_major_then_minor()
    {
        Assert.Multiple(() =>
        {
            Assert.That(new ProtocolVersion(1, 2), Is.LessThan(new ProtocolVersion(1, 10)));
            Assert.That(new ProtocolVersion(2, 0), Is.GreaterThan(new ProtocolVersion(1, 99)));
        });
    }

    [Test]
    public void Speaks_only_major_one() =>
        Assert.Multiple(() =>
        {
            Assert.That(SagaTimeoutsProtocol.SupportsMajor(1), Is.True);
            Assert.That(SagaTimeoutsProtocol.SupportsMajor(2), Is.False);
            Assert.That(SagaTimeoutsProtocol.Format(SagaTimeoutsProtocol.Latest), Is.EqualTo("saga-timeouts/1.0"));
        });

    [Test]
    public void A_feature_is_supported_from_the_version_that_introduced_it_within_the_same_major()
    {
        var feature = new ProtocolFeature("x", new ProtocolVersion(1, 1));

        Assert.Multiple(() =>
        {
            Assert.That(feature.IsSupportedBy(new ProtocolVersion(1, 0)), Is.False);
            Assert.That(feature.IsSupportedBy(new ProtocolVersion(1, 1)), Is.True);
            Assert.That(feature.IsSupportedBy(new ProtocolVersion(1, 2)), Is.True);
            Assert.That(feature.IsSupportedBy(new ProtocolVersion(2, 0)), Is.False);
        });
    }
}
