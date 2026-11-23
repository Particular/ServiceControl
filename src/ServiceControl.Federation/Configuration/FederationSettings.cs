namespace ServiceControl.Federation.Configuration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// Settings for the federated API a primary instance hosts when federation is enabled. Each member is
/// one independent ServiceControl installation: a primary instance (with its own audit instances behind
/// it) and, optionally, a Monitoring instance.
/// </summary>
public class FederationSettings
{
    public const string DefaultPrimaryPathBase = "/api";
    public const string DefaultMonitoringPathBase = "/federation/monitoring";

    /// <summary>
    /// The address a local member's requests carry when its <c>api_uri</c> is not set. Nothing connects
    /// to it; only its scheme, host and path reach the hosting instance's pipeline.
    /// </summary>
    public const string DefaultLocalPrimaryUrl = "http://localhost/api/instance/";

    public string DisplayName { get; set; } = "ServiceControl (federated)";

    /// <summary>
    /// The federated installations. The first member is the lead member: it answers instance-wide
    /// questions that cannot be aggregated, and its answer wins conflicts.
    /// </summary>
    public List<MemberSettings> Members { get; set; } = [];

    public TimeSpan MemberTimeout { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Timeout for streamed transfers such as message bodies and usage report downloads.
    /// </summary>
    public TimeSpan TransferTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan HealthProbeInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The deepest row a sorted page merge asks each member for. Pages beyond it fall back to the
    /// approximate per-member page union and say so in <c>X-Particular-Incomplete-Results</c>.
    /// </summary>
    public int DeepPagingMaxRows { get; set; } = 1000;

    public string PrimaryPathBase { get; set; } = DefaultPrimaryPathBase;

    public string MonitoringPathBase { get; set; } = DefaultMonitoringPathBase;

    public bool HasMonitoring => Members.Any(m => m.Type == MemberType.Monitoring || !string.IsNullOrWhiteSpace(m.MonitoringUrl));

    public void Validate()
    {
        if (Members.Count == 0)
        {
            throw new InvalidOperationException("Federation is enabled but no federated instances are configured. List them in the FederatedInstances setting.");
        }

        foreach (var member in Members)
        {
            if (string.IsNullOrWhiteSpace(member.Key) || !member.Key.All(c => char.IsAsciiLetterOrDigit(c) || (c is '-' or '_')))
            {
                throw new InvalidOperationException($"Federated instance key '{member.Key}' is invalid. Use letters, digits, '-' or '_'.");
            }

            if (!Uri.TryCreate(member.PrimaryUrl, UriKind.Absolute, out _))
            {
                throw new InvalidOperationException($"Federated instance '{member.Key}' has an invalid api_uri '{member.PrimaryUrl}'.");
            }

            if (!string.IsNullOrWhiteSpace(member.MonitoringUrl) && !Uri.TryCreate(member.MonitoringUrl, UriKind.Absolute, out _))
            {
                throw new InvalidOperationException($"Federated instance '{member.Key}' has an invalid monitoring_uri '{member.MonitoringUrl}'.");
            }

            if (member.Type != MemberType.Primary && !string.IsNullOrWhiteSpace(member.MonitoringUrl))
            {
                throw new InvalidOperationException($"Federated instance '{member.Key}' is of type '{member.Type}' and cannot have a monitoring_uri. List the Monitoring instance as its own instance of type 'monitoring'.");
            }

            if (member.Type != MemberType.Primary && member.Local)
            {
                throw new InvalidOperationException($"Federated instance '{member.Key}' is of type '{member.Type}' and cannot be 'local'. Only the hosting primary instance is served in process.");
            }

            if (member.Type != MemberType.Audit && member.Owned)
            {
                throw new InvalidOperationException($"Federated instance '{member.Key}' is of type '{member.Type}' and cannot be 'owned'. Only audit instances are owned by the hosting primary instance.");
            }
        }

        if (Members[0].Type != MemberType.Primary)
        {
            throw new InvalidOperationException($"The first federated instance, '{Members[0].Key}', is the lead member and must be a primary instance.");
        }

        if (Members.Count(m => m.Local) > 1)
        {
            throw new InvalidOperationException("More than one federated instance is marked 'local'. Only the hosting instance can be served in process.");
        }

        var duplicate = Members.GroupBy(m => m.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
        {
            throw new InvalidOperationException($"Federated instance key '{duplicate.Key}' is used more than once. Give the instances distinct 'key' values.");
        }

        if (DeepPagingMaxRows < 1)
        {
            throw new InvalidOperationException("DeepPagingMaxRows must be at least 1.");
        }
    }

    /// <summary>
    /// Parses the <c>FederatedInstances</c> setting, a JSON array in the style of <c>RemoteInstances</c>:
    /// <c>[{"api_uri": "http://host:33333/api/", "monitoring_uri": "http://host:33633/", "key": "eu", "name": "Europe"}]</c>.
    /// Only <c>api_uri</c> is required. A missing key is derived from the host and port of <c>api_uri</c>.
    /// <c>type</c> is <c>primary</c> (the default), <c>audit</c> or <c>monitoring</c>. An audit instance can be <c>owned</c>.
    /// </summary>
    public static MemberSettings[] ParseMembers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        var members = JsonSerializer.Deserialize<MemberSettings[]>(json) ?? [];
        foreach (var member in members.Where(m => m.Local && string.IsNullOrWhiteSpace(m.PrimaryUrl)))
        {
            member.PrimaryUrl = DefaultLocalPrimaryUrl;
        }

        foreach (var member in members.Where(m => string.IsNullOrWhiteSpace(m.Key)))
        {
            member.Key = KeyFrom(member.PrimaryUrl);
        }

        return members;
    }

    /// <summary>
    /// An owned audit instance member with a key derived from its URL, as a <c>RemoteInstances</c> entry becomes one.
    /// </summary>
    public static MemberSettings AuditMember(string apiUrl) => new() { Type = MemberType.Audit, PrimaryUrl = apiUrl, Key = KeyFrom(apiUrl), Owned = true };

    /// <summary>
    /// A key that stays the same while the URL does, so ids that embed it remain routable.
    /// </summary>
    static string KeyFrom(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        var key = new StringBuilder();
        foreach (var c in $"{uri.Host}-{uri.Port}".ToLowerInvariant())
        {
            key.Append((char.IsAsciiLetterOrDigit(c) || c == '-') ? c : '-');
        }

        return key.ToString();
    }
}

public class MemberSettings
{
    /// <summary>
    /// Short, stable identifier. It appears in synthesised ids such as <c>instance_id</c>, so changing it
    /// breaks links a client has cached.
    /// </summary>
    [JsonPropertyName("key")]
    public string Key { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>
    /// The instance type, which decides the API that <c>api_uri</c> serves. Defaults to <c>primary</c>.
    /// </summary>
    [JsonPropertyName("type")]
    public MemberType Type { get; set; } = MemberType.Primary;

    /// <summary>
    /// The API root of the instance, for example <c>http://host:33333/api/</c> for a primary instance,
    /// <c>http://host:44444/api/</c> for an audit instance or <c>http://host:33633/</c> for a Monitoring instance.
    /// </summary>
    [JsonPropertyName("api_uri")]
    public string PrimaryUrl { get; set; } = "";

    /// <summary>
    /// Served by the hosting primary in process instead of over HTTP, so the federation never needs an
    /// address at which the hosting instance can reach itself. Only the primary surface is local; a
    /// <c>monitoring_uri</c> is still called over HTTP.
    /// </summary>
    [JsonPropertyName("local")]
    public bool Local { get; set; }

    /// <summary>
    /// An audit instance of the hosting primary's own installation rather than of another federated
    /// primary. Only owned audit instances count toward the hosting primary's usage report.
    /// </summary>
    [JsonPropertyName("owned")]
    public bool Owned { get; set; }

    /// <summary>
    /// The Monitoring instance root, for example <c>http://host:33633/</c>. Optional.
    /// </summary>
    [JsonPropertyName("monitoring_uri")]
    public string? MonitoringUrl { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<MemberType>))]
public enum MemberType
{
    [JsonStringEnumMemberName("primary")]
    Primary,

    [JsonStringEnumMemberName("audit")]
    Audit,

    [JsonStringEnumMemberName("monitoring")]
    Monitoring
}
