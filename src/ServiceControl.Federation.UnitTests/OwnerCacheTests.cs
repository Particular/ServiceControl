namespace ServiceControl.Federation.UnitTests;

using NUnit.Framework;
using Routing;

[TestFixture]
class OwnerCacheTests
{
    [Test]
    public void A_custom_check_listed_by_document_id_is_found_by_its_guid()
    {
        var cache = new OwnerCache();
        cache.Record(OwnedRecord.CustomCheck, "CustomChecks/6a60c57c-d7bb-88e1-2039-d0f5ac0ff088", "eu");

        Assert.That(cache.Find(OwnedRecord.CustomCheck, "6a60c57c-d7bb-88e1-2039-d0f5ac0ff088"), Is.EquivalentTo(new[] { "eu" }));
    }

    [Test]
    public void Other_records_keep_their_ids_as_listed()
    {
        var cache = new OwnerCache();
        cache.Record(OwnedRecord.Redirect, "CustomChecks/1", "eu");

        Assert.That(cache.Find(OwnedRecord.Redirect, "1"), Is.Null);
    }
}
