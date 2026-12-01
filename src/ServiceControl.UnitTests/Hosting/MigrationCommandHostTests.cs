namespace ServiceControl.UnitTests.Hosting;

using System;
using NUnit.Framework;
using ServiceControl.Hosting.Commands;
using ServiceControl.Persistence.DataMigration;

[TestFixture]
class MigrationCommandHostTests
{
    [Test]
    public void A_wrapped_failure_prints_the_cause_after_the_message_each_with_its_type()
    {
        var failure = new InvalidOperationException("An exception has been raised that is likely due to a transient failure. See the inner exception.", new TimeoutException("The database did not answer within 30 seconds."));

        Assert.That(MigrationCommandHost.ErrorText(failure, "--start-data-migration").Split(Environment.NewLine), Is.EqualTo(new[]
        {
            "InvalidOperationException: An exception has been raised that is likely due to a transient failure. See the inner exception.",
            "TimeoutException: The database did not answer within 30 seconds."
        }));
    }

    [Test]
    public void A_quoted_cause_is_printed_once_and_a_quoted_conflict_still_gets_the_advice()
    {
        var conflict = new MigrationCheckpointConflictException("Checkpoint KnownEndpoints was saved from version 3, which the stored row no longer holds.");
        var wrapper = new Exception($"The required copy stopped because another writer saved a migration checkpoint. {conflict.Message}", conflict);
        var check = new Exception($"Migration check 'the migration source opens' failed, so this run has copied nothing. {wrapper.Message}", wrapper);

        Assert.That(MigrationCommandHost.ErrorText(check, "--start-data-migration").Split(Environment.NewLine), Is.EqualTo(new[]
        {
            $"Exception: {check.Message}",
            "ServiceControl or a migration is still running on this database. Stop it and run --start-data-migration again."
        }));
    }
}
