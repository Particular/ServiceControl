#nullable enable

namespace ServiceControl.Persistence.RavenDB;

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using ServiceControl.Persistence.DataMigration;

/// <summary>
/// The newest ServiceControl version whose database setup completed against this database. A migration reads it
/// to refuse a source that the migrating build has never run against.
/// </summary>
class VersionStamp
{
    public const string DocumentId = "VersionStamps/LastSuccessfulSetup";

    public string Version { get; set; } = string.Empty;

    public DateTime StampedAtUtc { get; set; }

    /// <summary>The version of this build, without the build metadata after '+'.</summary>
    public static string CurrentVersion { get; } = (typeof(VersionStamp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                                                    ?? typeof(VersionStamp).Assembly.GetName().Version!.ToString(4)).Split('+')[0];

    public static async Task Record(IDocumentStore store, string databaseName, TimeProvider timeProvider, CancellationToken cancellationToken = default)
    {
        using var session = store.OpenAsyncSession(databaseName);
        var stamp = await session.LoadAsync<VersionStamp>(DocumentId, cancellationToken);

        // A database never moves back: an older build running against it leaves the stamp alone.
        if (stamp is not null && IsNewer(stamp.Version, CurrentVersion))
        {
            return;
        }

        stamp ??= new VersionStamp();
        stamp.Version = CurrentVersion;
        stamp.StampedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        await session.StoreAsync(stamp, DocumentId, cancellationToken);
        await session.SaveChangesAsync(cancellationToken);
    }

    // shortcut: compares only the numeric part, so two prereleases of one version count as equal, upgrade when a prerelease needs ordering.
    static bool IsNewer(string stamped, string current) =>
        System.Version.TryParse(stamped.Split('-')[0], out var stampedVersion)
        && System.Version.TryParse(current.Split('-')[0], out var currentVersion)
        && stampedVersion > currentVersion;
}

/// <summary>Refuses a source whose last successful database setup was not by exactly this build's version.</summary>
class SourceHasRunThisVersionCheck(Func<IAsyncDocumentSession> openSession) : IMigrationStartupCheck
{
    public string Name => "the source database has been run by this version of ServiceControl";

    public string CheckedAgainst => VersionStamp.CurrentVersion;

    public async Task Run(CancellationToken cancellationToken = default)
    {
        using var session = openSession();
        var stamp = await session.LoadAsync<VersionStamp>(VersionStamp.DocumentId, cancellationToken);

        if (stamp?.Version == VersionStamp.CurrentVersion)
        {
            return;
        }

        var found = stamp is null ? "has no version recorded, so no version that records one has run against it" : $"was last run by version {stamp.Version}";
        throw new Exception(
            $"The RavenDB source {found}, and this build is version {VersionStamp.CurrentVersion}. Start version {VersionStamp.CurrentVersion} against the source on RavenDB, without MigrationMode, and let it finish starting. Then run the migration again.");
    }
}
