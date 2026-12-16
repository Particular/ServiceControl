namespace ServiceControl.Persistence.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NUnit.Framework;
using ServiceControl.CompositeViews.Messages;
using ServiceControl.Operations;
using ServiceControl.Persistence.Infrastructure;

// A keyword search pages the keys and joins them back to the table, so the wide rows are read only for the page.
class KeywordSearchPageKeysTests : ErrorIngestionTestBase
{
    readonly CommandTextRecorder recorder = new();

    public KeywordSearchPageKeysTests()
    {
        var registerBodyStorage = RegisterServices;
        RegisterServices = services =>
        {
            registerBodyStorage(services);
            PersistenceTestsContext.InterceptDatabaseCommands(services, recorder);
        };
    }

    [TestCase("time_sent", "desc")]
    [TestCase("message_type", "asc")]
    [TestCase("status", "asc")]
    public async Task A_keyword_page_keeps_its_order_count_and_payload(string sort, string direction)
    {
        var failures = await IngestMatchingFailures();
        var sortInfo = new SortInfo(sort, direction);

        var result = await MessagesViewStore.GetAllMessagesForSearch(Keyword, new PagingInfo(page: 2, pageSize: 2), sortInfo);

        var expected = sort == "message_type"
            ? failures.OrderBy(failure => failure.MessageType)
            : failures.OrderByDescending(failure => failure.TimeSent);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.QueryStats.TotalCount, Is.EqualTo(failures.Count));
            // Every failure has the same status, so the order that status sort leaves is the key order, which SQL Server and .NET compare differently.
            if (sort != "status")
            {
                Assert.That(result.Results.Select(view => view.Id), Is.EqualTo(expected.Skip(2).Take(2).Select(failure => failure.UniqueMessageIdString)));
            }

            Assert.That(result.Results, Has.Count.EqualTo(2));
            Assert.That(result.Results.Select(view => view.BodySize), Has.All.EqualTo(Body.Length));
            Assert.That(result.Results.Select(view => view.Headers.Single(header => header.Key == "NServiceBus.ExceptionInfo.Message").Value), Has.All.Contain(Keyword));
            Assert.That(PageStatement(), Does.Contain("INNER JOIN").And.Contain("CONTAINS").And.Contain("BodySearchText"));
        }
    }

    [Test]
    public async Task An_endpoint_keyword_page_keeps_the_endpoint_filter()
    {
        var failures = await IngestMatchingFailures();
        var sales = failures.Where(failure => failure.EndpointName == "Sales").OrderByDescending(failure => failure.TimeSent).ToList();

        var result = await MessagesViewStore.SearchEndpointMessages("Sales", Keyword, new PagingInfo(page: 2, pageSize: 2), new SortInfo("time_sent", "desc"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.QueryStats.TotalCount, Is.EqualTo(sales.Count));
            Assert.That(result.Results.Select(view => view.Id), Is.EqualTo(sales.Skip(2).Take(2).Select(failure => failure.UniqueMessageIdString)));
            Assert.That(PageStatement(), Does.Contain("INNER JOIN").And.Contain("ReceivingEndpointName"));
        }
    }

    [Test]
    public async Task A_blank_keyword_is_not_paged_by_key()
    {
        await IngestMatchingFailures();

        var result = await MessagesViewStore.GetAllMessagesForSearch(" ", new PagingInfo(page: 2, pageSize: 2), new SortInfo());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Results, Has.Count.EqualTo(2));
            Assert.That(PageStatement(), Does.Not.Contain("INNER JOIN"));
        }
    }

    static readonly byte[] Body = [1, 2, 3, 4, 5];
    const string Keyword = "zarquon";

    // Five Sales failures and one Billing failure match the keyword; one Sales failure does not.
    async Task<List<IngestedFailure>> IngestMatchingFailures()
    {
        var sent = new DateTime(2026, 7, 22, 10, 0, 0, DateTimeKind.Utc);
        var matching = Enumerable.Range(0, 6).Select(i => Failure(i, i == 3 ? "Billing" : "Sales", $"the {Keyword} overheated")).ToList();

        await Ingest([.. matching, Failure(6, "Sales", "the capacitor overheated")]);

        // The full text index fills asynchronously, so wait until every matching row is searchable.
        await WaitUntil(
            async () => (await MessagesViewStore.GetAllMessagesForSearch(Keyword, new PagingInfo(pageSize: 50), new SortInfo())).Results.Count == matching.Count,
            "The full text index holds every matching failure", TimeSpan.FromSeconds(30));
        recorder.Clear();

        return matching;

        IngestedFailure Failure(int i, string endpoint, string exceptionMessage) => new()
        {
            EndpointName = endpoint,
            ReceivingEndpoint = new EndpointDetails { Name = endpoint, Host = "Host", HostId = Guid.NewGuid() },
            MessageType = $"Type{i}",
            TimeSent = sent.AddMinutes(i),
            ExceptionMessage = exceptionMessage,
            Body = Body
        };
    }

    string PageStatement() => recorder.Statements.Last(statement => statement.Contains("OFFSET"));

    sealed class CommandTextRecorder : DbCommandInterceptor
    {
        readonly ConcurrentQueue<string> statements = new();

        public IEnumerable<string> Statements => statements;

        public void Clear() => statements.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            statements.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
