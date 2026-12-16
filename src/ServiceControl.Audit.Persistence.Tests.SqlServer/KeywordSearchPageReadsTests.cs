namespace ServiceControl.Audit.Persistence.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using Microsoft.Data.SqlClient;
    using NUnit.Framework;
    using ServiceControl.Audit.Auditing.MessagesView;
    using ServiceControl.Audit.Infrastructure;

    class KeywordSearchPageReadsTests : EFPersistenceTestFixture
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task A_keyword_page_is_in_time_sent_order_with_its_payload_and_reads_little(bool withEndpoint)
        {
            await Seed();

            var page = new PagingInfo(page: 2, pageSize: PageSize);
            var result = await Search(new SortInfo("time_sent", "desc"));
            var pageReads = await PageQueryReads("TimeSent");
            var byMessageType = await Search(new SortInfo("message_type", "desc"));
            var messageTypePageReads = await PageQueryReads("MessageType");

            // Matching rows are every hundredth row. TimeSent and MessageType sort in opposite directions.
            var expectedTimeSent = Enumerable.Range(PageSize, PageSize).Select(match => TimeSent.AddSeconds(-100 * match));
            var expectedByMessageType = Enumerable.Range((Rows / 100) - (2 * PageSize), PageSize).Reverse().Select(match => TimeSent.AddSeconds(-100 * match));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.QueryStats.TotalCount, Is.EqualTo(Rows / 100));
                Assert.That(result.Results.Select(message => message.TimeSent), Is.EqualTo(expectedTimeSent));
                Assert.That(result.Results.Select(message => PaddingLength(message)), Has.All.EqualTo(PaddingSize));
                Assert.That(pageReads, Is.Not.Empty, "The page query was not found in the plan cache.");
                Assert.That(pageReads, Has.All.LessThan(MaxReads));
                Assert.That(byMessageType.Results.Select(message => message.TimeSent), Is.EqualTo(expectedByMessageType));
                Assert.That(messageTypePageReads, Is.Not.Empty, "The alternate sort did not page keys before joining the payload.");
            }

            Task<QueryResult<IList<MessagesView>>> Search(SortInfo sort) => withEndpoint
                ? MessagesViewStore.QueryMessagesByReceivingEndpointAndKeyword(Endpoint, Keyword, page, sort, cancellationToken: TestTimeoutCancellationToken)
                : MessagesViewStore.QueryMessages(Keyword, page, sort, cancellationToken: TestTimeoutCancellationToken);
        }

        static int PaddingLength(MessagesView message) => message.Headers.Single(header => header.Key == "Padding").Value.Length;

        // Each row carries wide headers, so reading every candidate row costs what it costs in production.
        async Task Seed()
        {
            await using var connection = new SqlConnection(configuration.ConnectionString);
            await connection.OpenAsync(TestTimeoutCancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = $$"""
                WITH n AS (SELECT TOP ({{Rows}}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                INSERT [{{configuration.Schema}}].[AuditMessages] (CreatedOn, UniqueMessageId, TimeSent, ProcessedAt, MessageType, IsSystemMessage, Status, ReceivingEndpointName, HeadersJson, BodyState, BodySize)
                SELECT DATEADD(hour, -(i % 168), @sent), NEWID(), DATEADD(second, -i, @sent), DATEADD(second, -i, @sent), RIGHT(CONCAT('00000', i), 5), 0, 1, @endpoint,
                       N'{"Padding": "' + REPLICATE(N'x', {{PaddingSize}}) + N'", "Order.Reference": "' + CASE WHEN i % 100 = 0 THEN @keyword ELSE N'other' END + N'"}', 0, 0
                FROM n;
                UPDATE STATISTICS [{{configuration.Schema}}].[AuditMessages] WITH FULLSCAN;
                """;
            command.Parameters.AddWithValue("@sent", TimeSent);
            command.Parameters.AddWithValue("@endpoint", Endpoint);
            command.Parameters.AddWithValue("@keyword", Keyword);
            await command.ExecuteNonQueryAsync(TestTimeoutCancellationToken);
        }

        async Task<List<long>> PageQueryReads(string sortColumn)
        {
            await using var connection = new SqlConnection(configuration.ConnectionString);
            await connection.OpenAsync(TestTimeoutCancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT qs.last_logical_reads
                FROM sys.dm_exec_query_stats AS qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
                WHERE CHARINDEX(@table, st.text) > 0 AND CHARINDEX('CONTAINS', st.text) > 0 AND CHARINDEX('OFFSET', st.text) > 0
                  AND CHARINDEX('INNER JOIN', st.text) > 0 AND CHARINDEX(@sort, st.text) > 0
                """;
            command.Parameters.AddWithValue("@table", $"[{configuration.Schema}].[AuditMessages]");
            command.Parameters.AddWithValue("@sort", $".[{sortColumn}] DESC");

            var reads = new List<long>();
            await using var reader = await command.ExecuteReaderAsync(TestTimeoutCancellationToken);
            while (await reader.ReadAsync(TestTimeoutCancellationToken))
            {
                reads.Add(reader.GetInt64(0));
            }

            return reads;
        }

        const string Endpoint = "Sales";
        const string Keyword = "meridian";
        const int Rows = 20_000;
        const int PaddingSize = 2_000;
        const int PageSize = 50;

        // Reading each candidate row's wide headers costs 1,100 or more; paging by key costs about 350.
        const long MaxReads = 700;
    }
}
