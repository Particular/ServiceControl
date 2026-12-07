namespace ServiceControl.Audit.Persistence.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Microsoft.Data.SqlClient;
    using NUnit.Framework;
    using ServiceControl.Audit.Infrastructure;

    class SystemMessageCountReadsTests : EFPersistenceTestFixture
    {
        [Test]
        public async Task Counting_all_messages_without_system_messages_reads_only_an_index()
        {
            await Seed();

            var result = await MessagesViewStore.GetMessages(false, new PagingInfo(pageSize: 50), new SortInfo("time_sent", "desc"), cancellationToken: TestTimeoutCancellationToken);
            var countReads = await CountQueryReads(forEndpoint: false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.QueryStats.TotalCount, Is.EqualTo(19_000));
                Assert.That(countReads, Is.Not.Empty, "The count query was not found in the plan cache.");
                Assert.That(countReads, Has.All.LessThan(MaxReads));
            }
        }

        [Test]
        public async Task Counting_an_endpoints_messages_without_system_messages_reads_only_an_index()
        {
            await Seed();

            var result = await MessagesViewStore.QueryMessagesByReceivingEndpoint(false, BusyEndpoint, new PagingInfo(pageSize: 50), new SortInfo("time_sent", "desc"), cancellationToken: TestTimeoutCancellationToken);
            var countReads = await CountQueryReads(forEndpoint: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.QueryStats.TotalCount, Is.EqualTo(11_000));
                Assert.That(countReads, Is.Not.Empty, "The count query was not found in the plan cache.");
                Assert.That(countReads, Has.All.LessThan(MaxReads));
            }
        }

        [Test]
        public async Task Counting_a_quiet_endpoints_messages_reads_only_its_own_rows()
        {
            await Seed();

            var result = await MessagesViewStore.QueryMessagesByReceivingEndpoint(false, QuietEndpoint, new PagingInfo(pageSize: 50), new SortInfo("time_sent", "desc"), cancellationToken: TestTimeoutCancellationToken);
            var countReads = await CountQueryReads(forEndpoint: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.QueryStats.TotalCount, Is.EqualTo(8));
                Assert.That(countReads, Is.Not.Empty, "The count query was not found in the plan cache.");
                Assert.That(countReads, Has.All.LessThan(MaxQuietReads));
            }
        }

        [Test]
        public async Task Counting_a_quiet_endpoints_audits_per_day_reads_only_its_own_rows()
        {
            var now = configuration.TimeProvider.GetUtcNow().UtcDateTime;
            await Seed(new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc));

            var result = await MessagesViewStore.QueryAuditCounts(QuietEndpoint, TestTimeoutCancellationToken);
            var countReads = await CountQueryReads(forEndpoint: true, perDay: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Results.Sum(day => day.Count), Is.EqualTo(8));
                Assert.That(countReads, Is.Not.Empty, "The per-day count query was not found in the plan cache.");
                Assert.That(countReads, Has.All.LessThan(MaxQuietReads));
            }
        }

        Task Seed() => Seed(TimeSent);

        // Wide headers make each row fill about half a page, as real audit rows do, so reading the table costs what it costs in production.
        async Task Seed(DateTime hour)
        {
            await using var connection = new SqlConnection(configuration.ConnectionString);
            await connection.OpenAsync(TestTimeoutCancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = $$"""
                WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                INSERT [{{configuration.Schema}}].[AuditMessages] (CreatedOn, UniqueMessageId, TimeSent, ProcessedAt, IsSystemMessage, Status, ReceivingEndpointName, HeadersJson, BodyState, BodySize)
                SELECT DATEADD(hour, -(i % 168), @hour), NEWID(), DATEADD(second, i % 3600, DATEADD(hour, -(i % 168), @hour)), DATEADD(hour, -(i % 168), @hour),
                       CASE WHEN i % 20 = 0 THEN 1 ELSE 0 END, 1, CASE WHEN i % 2500 = 7 THEN @quiet WHEN i % 10 < 6 THEN @busy ELSE @other END, N'{"Padding": "' + REPLICATE(N'x', 2000) + N'"}', 0, 0
                FROM n;
                UPDATE STATISTICS [{{configuration.Schema}}].[AuditMessages] WITH FULLSCAN;
                """;
            command.Parameters.AddWithValue("@hour", hour);
            command.Parameters.AddWithValue("@quiet", QuietEndpoint);
            command.Parameters.AddWithValue("@busy", BusyEndpoint);
            command.Parameters.AddWithValue("@other", OtherEndpoint);
            await command.ExecuteNonQueryAsync(TestTimeoutCancellationToken);
        }

        async Task<List<long>> CountQueryReads(bool forEndpoint, bool perDay = false)
        {
            await using var connection = new SqlConnection(configuration.ConnectionString);
            await connection.OpenAsync(TestTimeoutCancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT qs.last_logical_reads
                FROM sys.dm_exec_query_stats AS qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
                WHERE CHARINDEX(@table, st.text) > 0 AND CHARINDEX('COUNT_BIG', st.text) > 0
                  AND (CASE WHEN CHARINDEX('@endpointName', st.text) > 0 THEN 1 ELSE 0 END) = @forEndpoint
                  AND (CASE WHEN CHARINDEX('GROUP BY', st.text) > 0 THEN 1 ELSE 0 END) = @perDay
                """;
            command.Parameters.AddWithValue("@table", $"[{configuration.Schema}].[AuditMessages]");
            command.Parameters.AddWithValue("@forEndpoint", forEndpoint ? 1 : 0);
            command.Parameters.AddWithValue("@perDay", perDay ? 1 : 0);

            var reads = new List<long>();
            await using var reader = await command.ExecuteReaderAsync(TestTimeoutCancellationToken);
            while (await reader.ReadAsync(TestTimeoutCancellationToken))
            {
                reads.Add(reader.GetInt64(0));
            }

            return reads;
        }

        const string BusyEndpoint = "Sales";
        const string OtherEndpoint = "Billing";
        const string QuietEndpoint = "Rare";

        // Without IsSystemMessage in the TimeSent indexes, each count reads about 20,000.
        const long MaxReads = 1_000;

        // Without IsSystemMessage and ProcessedAt in the endpoint index, the quiet endpoint's counts read 20 or more.
        const long MaxQuietReads = 10;
    }
}
