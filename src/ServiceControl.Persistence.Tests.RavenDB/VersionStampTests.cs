namespace ServiceControl.Persistence.Tests.RavenDB;

using System;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.Persistence.RavenDB;

[TestFixture]
class VersionStampTests : RavenPersistenceTestBase
{
    RavenPersisterSettings Settings => (RavenPersisterSettings)PersistenceSettings;

    async Task<VersionStamp> LoadStamp()
    {
        using var session = DocumentStore.OpenAsyncSession(Settings.DatabaseName);
        return await session.LoadAsync<VersionStamp>(VersionStamp.DocumentId);
    }

    Task Check() => new SourceHasRunThisVersionCheck(() => DocumentStore.OpenAsyncSession(Settings.DatabaseName)).Run();

    async Task Store(string version)
    {
        using var session = DocumentStore.OpenAsyncSession(Settings.DatabaseName);
        await session.StoreAsync(new VersionStamp { Version = version }, VersionStamp.DocumentId);
        await session.SaveChangesAsync();
    }

    // The fixture host has already run setup, so start from a clean slate.
    async Task Clear()
    {
        using var session = DocumentStore.OpenAsyncSession(Settings.DatabaseName);
        session.Delete(VersionStamp.DocumentId);
        await session.SaveChangesAsync();
    }

    [Test]
    public async Task Setup_stamps_the_current_version_and_the_check_passes()
    {
        await new DatabaseSetup(Settings, DocumentStore).Execute();

        Assert.That((await LoadStamp()).Version, Is.EqualTo(VersionStamp.CurrentVersion));
        Assert.DoesNotThrowAsync(Check);
    }

    [Test]
    public async Task Setup_in_maintenance_mode_does_not_stamp()
    {
        await Clear();
        Settings.MaintenanceMode = true;

        await new DatabaseSetup(Settings, DocumentStore).Execute();

        Assert.That(await LoadStamp(), Is.Null);
    }

    [Test]
    public async Task The_check_refuses_a_source_with_no_stamp()
    {
        await Clear();

        Assert.That(Check, Throws.Exception.Message.Contains("no version recorded"));
    }

    [TestCase("0.0.1")]
    [TestCase("999.0.0")]
    public async Task The_check_refuses_any_other_version(string stamped)
    {
        await Store(stamped);

        Assert.That(Check, Throws.Exception.Message.Contains(stamped));
    }

    [Test]
    public async Task Setup_does_not_lower_a_newer_stamp()
    {
        await Store("999.0.0");

        await new DatabaseSetup(Settings, DocumentStore).Execute();

        Assert.That((await LoadStamp()).Version, Is.EqualTo("999.0.0"));
    }

    [Test]
    public async Task Setup_raises_an_older_stamp()
    {
        await Store("0.0.1");

        await new DatabaseSetup(Settings, DocumentStore).Execute();

        Assert.That((await LoadStamp()).Version, Is.EqualTo(VersionStamp.CurrentVersion));
    }
}
