namespace ServiceControl.Federation.Members;

using System;
using System.Collections.Generic;
using Configuration;

/// <summary>
/// One of the APIs a ServiceControl instance type exposes. A member serves the surfaces of its type:
/// a primary instance the primary surface and, optionally, the monitoring surface of the Monitoring
/// instance installed with it; an audit instance the audit surface; a Monitoring instance the monitoring surface.
/// </summary>
public enum Surface
{
    Primary,
    Audit,
    Monitoring
}

/// <summary>
/// Runtime view of one configured instance, including its last observed health and version per surface.
/// </summary>
public sealed class Member : IEquatable<Member>
{
    public Member(MemberSettings settings, bool isLead)
    {
        Key = settings.Key;
        Name = string.IsNullOrWhiteSpace(settings.Name) ? settings.Key : settings.Name;
        Type = settings.Type;
        IsLead = isLead;
        IsLocal = settings.Local;
        IsOwned = settings.Owned;

        var apiSurface = settings.Type switch
        {
            MemberType.Audit => Surface.Audit,
            MemberType.Monitoring => Surface.Monitoring,
            MemberType.Primary => Surface.Primary,
            _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Type, "Unknown member type")
        };
        surfaces[apiSurface] = new SurfaceState(WithTrailingSlash(settings.PrimaryUrl));

        if (settings.Type == MemberType.Primary && !string.IsNullOrWhiteSpace(settings.MonitoringUrl))
        {
            surfaces[Surface.Monitoring] = new SurfaceState(WithTrailingSlash(settings.MonitoringUrl));
        }
    }

    public string Key { get; }

    public string Name { get; }

    public MemberType Type { get; }

    public bool IsLead { get; }

    /// <summary>
    /// The hosting primary, whose primary surface is called in process rather than over HTTP.
    /// </summary>
    public bool IsLocal { get; }

    /// <summary>
    /// An audit instance of the hosting primary's own installation.
    /// </summary>
    public bool IsOwned { get; }

    public bool IsServedInProcess(Surface surface) => IsLocal && surface == Surface.Primary;

    public Uri? BaseUri(Surface surface) => surfaces.TryGetValue(surface, out var state) ? state.BaseUri : null;

    public bool Serves(Surface surface) => surfaces.ContainsKey(surface);

    /// <summary>
    /// Set when a connection attempt failed. Requests skip the member until the health probe succeeds,
    /// so a dead member does not cost a timeout on every poll.
    /// </summary>
    public bool IsUnavailable(Surface surface) => surfaces.TryGetValue(surface, out var state) && state.Unavailable;

    public void MarkUnavailable(Surface surface, bool unavailable)
    {
        if (surfaces.TryGetValue(surface, out var state))
        {
            state.Unavailable = unavailable;
        }
    }

    public string? Version(Surface surface) => surfaces.TryGetValue(surface, out var state) ? state.Version : null;

    public void RecordVersion(Surface surface, string? version)
    {
        if (!string.IsNullOrWhiteSpace(version) && surfaces.TryGetValue(surface, out var state))
        {
            state.Version = version;
        }
    }

    public override string ToString() => Key;

    public bool Equals(Member? other) => other != null && string.Equals(Key, other.Key, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => Equals(obj as Member);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Key);

    static Uri WithTrailingSlash(string url) => new(url.EndsWith('/') ? url : url + "/");

    readonly Dictionary<Surface, SurfaceState> surfaces = [];

    sealed class SurfaceState(Uri baseUri)
    {
        public Uri BaseUri { get; } = baseUri;

        public volatile bool Unavailable;

        public volatile string? Version;
    }
}
