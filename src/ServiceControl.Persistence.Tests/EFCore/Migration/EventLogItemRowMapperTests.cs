namespace ServiceControl.Persistence.Tests;

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ServiceControl.EventLog;
using ServiceControl.Persistence.EFCore.DataMigration;
using ServiceControl.Persistence.EFCore.DbContexts;

class EventLogItemRowMapperTests : PersistenceTestBase
{
    [Test]
    public async Task Sets_every_mapped_property()
    {
        await using var scope = ServiceProvider.CreateAsyncScope();
        var model = scope.ServiceProvider.GetRequiredService<ServiceControlDbContext>().Model;

        var entity = EventLogItemRowMapper.Map(new EventLogItem
        {
            Description = "Sales failed to process",
            // Critical is the enum's zero, so it would read as unset.
            Severity = Severity.Error,
            RaisedAt = new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc),
            RelatedTo = ["FailedMessages/1"],
            Category = "MessageFailures",
            EventType = "MessageFailed"
        });

        MigrationEntityCoverage.AssertEveryMappedPropertyIsSet(model, entity);
    }

    [Test]
    public void Stores_a_null_description_and_related_to_as_empty_values_as_the_product_does()
    {
        var entity = EventLogItemRowMapper.Map(new EventLogItem
        {
            Description = null,
            RelatedTo = null,
            Category = "MessageFailures",
            EventType = "MessageFailed"
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(entity.Description, Is.Not.Null.And.Empty, "the column is NOT NULL, so a null would fail the whole batch");
            Assert.That(entity.RelatedTo, Is.Not.Null.And.Empty, "the column is NOT NULL, so a null would fail the whole batch");
        }
    }
}
