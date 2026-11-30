namespace ServiceControl.Audit.Persistence.Tests
{
    using System;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.DependencyInjection;
    using NServiceBus.CustomChecks;
    using NUnit.Framework;
    using ServiceControl.Audit.Persistence.EFCore.Implementation;
    using ServiceControl.Audit.Persistence.EFCore.Infrastructure;
    using ServiceControl.Audit.Persistence.EFCore.Infrastructure.Metrics;

    class EFRetentionCustomCheckTests : EFPersistenceTestFixture
    {
        static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(1);

        AuditRetentionCustomCheck Check => ServiceProvider.GetServices<ICustomCheck>().OfType<AuditRetentionCustomCheck>().Single();

        public override Task Setup()
        {
            SetSettings = settings => settings.AuditRetentionPeriod = RetentionPeriod;
            return base.Setup();
        }

        [Test]
        public async Task Check_passes_when_no_row_expired()
        {
            await Ingest(MakeMessage());
            await IngestSagaSnapshot();

            Assert.That((await Check.PerformCheck()).HasFailed, Is.False);
        }

        [Test]
        public async Task Check_passes_while_expired_rows_are_within_the_tolerance()
        {
            await Ingest(MakeMessage());
            await IngestSagaSnapshot();

            configuration.TimeProvider.Advance(RetentionPeriod + AuditRetentionCustomCheck.Tolerance - TimeSpan.FromHours(1));

            Assert.That((await Check.PerformCheck()).HasFailed, Is.False);
        }

        [Test]
        public async Task Check_fails_when_expired_rows_stay_and_no_sweep_ran()
        {
            await Ingest(MakeMessage());
            await IngestSagaSnapshot();

            configuration.TimeProvider.Advance(TimeSpan.FromDays(3));
            var result = await Check.PerformCheck();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.HasFailed, Is.True);
                Assert.That(result.FailureReason, Does.Contain(nameof(AuditRetentionEntity.AuditMessages)).And.Contain(nameof(AuditRetentionEntity.SagaSnapshots)));
                Assert.That(result.FailureReason, Does.Contain("No sweep failed"));
            }
        }

        [Test]
        public async Task Check_passes_when_sweeps_fail_and_no_row_is_overdue()
        {
            await Ingest(MakeMessage());

            FailThreeSweeps();

            Assert.That((await Check.PerformCheck()).HasFailed, Is.False);
        }

        [Test]
        public async Task Check_gives_the_reason_of_a_sweep_that_failed_before_its_passes()
        {
            await Ingest(MakeMessage());
            configuration.TimeProvider.Advance(TimeSpan.FromDays(3));

            Assert.ThrowsAsync<InvalidOperationException>(() => CreateRetentionWithUnreachableDatabase().SweepNow());
            var result = await Check.PerformCheck();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.HasFailed, Is.True);
                Assert.That(result.FailureReason, Does.Contain(UnreachableRetentionLock.Reason));
            }
        }

        [Test]
        public async Task Check_gives_the_reason_of_a_sweep_that_left_expired_rows_behind()
        {
            await Ingest(MakeMessage());
            configuration.TimeProvider.Advance(TimeSpan.FromDays(3));

            await ActivatorUtilities.CreateInstance<AuditRetention>(ServiceProvider, new BusyAuditPartitions()).SweepNow();
            var result = await Check.PerformCheck();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.HasFailed, Is.True);
                Assert.That(result.FailureReason, Does.Contain("too busy"));
            }
        }

        [TestCase(AuditRetentionEntity.AuditMessages, AuditRetentionEntity.SagaSnapshots)]
        [TestCase(AuditRetentionEntity.SagaSnapshots, AuditRetentionEntity.AuditMessages)]
        public async Task Check_names_only_the_rows_that_a_failing_pass_left(AuditRetentionEntity failing, AuditRetentionEntity other)
        {
            await Ingest(MakeMessage());
            await IngestSagaSnapshot();
            configuration.TimeProvider.Advance(TimeSpan.FromDays(3));
            var partitions = new FailingAuditPartitions(failing, ServiceProvider.GetRequiredService<IAuditPartitionManager>());

            await ActivatorUtilities.CreateInstance<AuditRetention>(ServiceProvider, partitions).SweepNow();
            var result = await Check.PerformCheck();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.HasFailed, Is.True);
                Assert.That(result.FailureReason, Does.Contain($"{failing} from").And.Not.Contain($"{other} from"));
                Assert.That(result.FailureReason, Does.Contain(FailingAuditPartitions.Reason));
            }
        }

        [Test]
        public async Task Check_names_the_command_timeout_setting_when_a_pass_exceeds_the_command_timeout()
        {
            await Ingest(MakeMessage());
            configuration.TimeProvider.Advance(TimeSpan.FromDays(3));
            var partitions = new FailingAuditPartitions(AuditRetentionEntity.AuditMessages, ServiceProvider.GetRequiredService<IAuditPartitionManager>(), failsWithCommandTimeout: true);

            await ActivatorUtilities.CreateInstance<AuditRetention>(ServiceProvider, partitions).SweepNow();
            var result = await Check.PerformCheck();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.HasFailed, Is.True);
                Assert.That(result.FailureReason, Does.Contain("ServiceControl.Audit/Database/CommandTimeout"));
            }
        }

        [Test]
        public async Task A_successful_sweep_clears_the_failure()
        {
            await Ingest(MakeMessage());
            configuration.TimeProvider.Advance(TimeSpan.FromDays(3));
            FailThreeSweeps();
            var beforeSweep = await Check.PerformCheck();

            await configuration.CreateRetention().SweepNow();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(beforeSweep.HasFailed, Is.True);
                Assert.That((await Check.PerformCheck()).HasFailed, Is.False);
            }
        }

        [Test]
        public async Task A_sweep_skipped_for_the_lock_leaves_the_failure_in_place()
        {
            await Ingest(MakeMessage());
            configuration.TimeProvider.Advance(TimeSpan.FromDays(3));

            await using (await ServiceProvider.GetRequiredService<IRetentionLock>().TryAcquire())
            {
                await configuration.CreateRetention().SweepNow();
            }

            Assert.That((await Check.PerformCheck()).HasFailed, Is.True);
        }

        void FailThreeSweeps()
        {
            var retention = CreateRetentionWithUnreachableDatabase();

            for (var sweep = 0; sweep < 3; sweep++)
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => retention.SweepNow());
            }
        }

        AuditRetention CreateRetentionWithUnreachableDatabase() =>
            ActivatorUtilities.CreateInstance<AuditRetention>(ServiceProvider, new UnreachableRetentionLock());

        sealed class UnreachableRetentionLock : IRetentionLock
        {
            public const string Reason = "The database is unreachable";

            public Task<IAsyncDisposable> TryAcquire(CancellationToken cancellationToken = default) =>
                Task.FromException<IAsyncDisposable>(new InvalidOperationException(Reason));
        }
    }
}
