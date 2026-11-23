namespace ServiceControl.Federation.UnitTests;

using System;
using System.Linq;
using Configuration;
using NUnit.Framework;

[TestFixture]
class FederationSettingsTests
{
    [Test]
    public void Instances_are_parsed_in_the_remote_instances_style()
    {
        var members = FederationSettings.ParseMembers("""
            [
              { "api_uri": "http://sc-eu:33333/api/", "monitoring_uri": "http://mon-eu:33633/", "key": "eu", "name": "Europe" },
              { "api_uri": "http://sc-us:33333/api/" }
            ]
            """);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(members.Select(m => m.Key), Is.EqualTo(new[] { "eu", "sc-us-33333" }), "a missing key is derived from the api_uri host and port");
            Assert.That(members[0].Name, Is.EqualTo("Europe"));
            Assert.That(members[0].MonitoringUrl, Is.EqualTo("http://mon-eu:33633/"));
            Assert.That(members[1].MonitoringUrl, Is.Null);
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("[]")]
    public void No_instances_fail_validation(string? json)
    {
        var settings = new FederationSettings { Members = [.. FederationSettings.ParseMembers(json)] };

        Assert.That(settings.Validate, Throws.InvalidOperationException.With.Message.Contains("FederatedInstances"));
    }

    [Test]
    public void Instances_that_derive_the_same_key_must_be_given_distinct_keys()
    {
        var settings = new FederationSettings
        {
            Members = [.. FederationSettings.ParseMembers("""[{ "api_uri": "http://localhost:33333/api/" }, { "api_uri": "http://localhost:33333/api" }]""")]
        };

        Assert.That(settings.Validate, Throws.InvalidOperationException.With.Message.Contains("distinct"));
    }

    [Test]
    public void Invalid_urls_fail_validation()
    {
        var settings = new FederationSettings { Members = [new MemberSettings { Key = "a", PrimaryUrl = "not a url" }] };

        Assert.That(settings.Validate, Throws.InstanceOf<InvalidOperationException>().With.Message.Contains("api_uri"));
    }

    [Test]
    public void Instance_types_are_parsed()
    {
        var members = FederationSettings.ParseMembers("""
            [
              { "api_uri": "http://sc:33333/api/" },
              { "api_uri": "http://audit:44444/api/", "type": "audit" },
              { "api_uri": "http://mon:33633/", "type": "monitoring" }
            ]
            """);

        Assert.That(members.Select(m => m.Type), Is.EqualTo(new[] { MemberType.Primary, MemberType.Audit, MemberType.Monitoring }));
    }

    [TestCase("""[{ "api_uri": "http://audit:44444/api/", "type": "audit" }]""", "lead member")]
    [TestCase("""[{ "api_uri": "http://sc:33333/api/" }, { "api_uri": "http://audit:44444/api/", "type": "audit", "monitoring_uri": "http://mon:33633/" }]""", "monitoring_uri")]
    [TestCase("""[{ "api_uri": "http://sc:33333/api/" }, { "api_uri": "http://audit:44444/api/", "type": "audit", "local": true }]""", "local")]
    [TestCase("""[{ "api_uri": "http://sc:33333/api/", "owned": true }]""", "owned")]
    [TestCase("""[{ "api_uri": "http://sc:33333/api/" }, { "api_uri": "http://mon:33633/", "type": "monitoring", "owned": true }]""", "owned")]
    public void Type_rules_are_validated(string json, string reason)
    {
        var settings = new FederationSettings { Members = [.. FederationSettings.ParseMembers(json)] };

        Assert.That(settings.Validate, Throws.InvalidOperationException.With.Message.Contains(reason));
    }

    [Test]
    public void An_audit_member_serves_only_the_audit_surface()
    {
        var member = new Members.Member(FederationSettings.AuditMember("http://audit:44444/api/"), isLead: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(member.Key, Is.EqualTo("audit-44444"));
            Assert.That(Enum.GetValues<Members.Surface>().Where(member.Serves), Is.EqualTo(new[] { Members.Surface.Audit }));
            Assert.That(member.BaseUri(Members.Surface.Audit), Is.EqualTo(new Uri("http://audit:44444/api/")));
        }
    }
}
