namespace ServiceControl.Audit.Persistence.EFCore.Implementation;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ServiceControl.Audit.Auditing;
using ServiceControl.Audit.Auditing.MessagesView;
using ServiceControl.Audit.Infrastructure;
using ServiceControl.Audit.Persistence.EFCore.Abstractions;
using ServiceControl.Audit.Persistence.EFCore.Entities;
using ServiceControl.Audit.Persistence.EFCore.Infrastructure;
using ServiceControl.Infrastructure;
using ServiceControl.SagaAudit;

sealed class AuditDataStore(
    IServiceScopeFactory scopeFactory,
    EFPersisterSettings settings,
    IFullTextSearchDialect fullTextSearch,
    TimeProvider timeProvider,
    ILogger<AuditDataStore> logger,
    IAuditBodyStoragePersistence? bodyStorage = null) : DataStoreBase(scopeFactory, settings), IAuditMessagesViewDataStore, ISagaHistoryDataStore
{
    public const int TotalCountCap = 100_000;

    const int SagaHistoryCap = 50_000;

    public Task<QueryResult<IList<MessagesView>>> GetMessages(bool includeSystemMessages, PagingInfo pagingInfo, SortInfo sortInfo, DateTimeRange? timeSentRange = null, CancellationToken cancellationToken = default) =>
        Page(messages => messages
            .IncludeSystemMessagesWhere(includeSystemMessages)
            .FilterBySentTimeRange(timeSentRange), pagingInfo, sortInfo, cancellationToken);

    public Task<QueryResult<IList<MessagesView>>> QueryMessages(string searchParam, PagingInfo pagingInfo, SortInfo sortInfo, DateTimeRange? timeSentRange = null, CancellationToken cancellationToken = default) =>
        Page(messages => Search(messages, searchParam)
            .FilterBySentTimeRange(timeSentRange), pagingInfo, sortInfo, cancellationToken, isKeywordSearch: !string.IsNullOrWhiteSpace(searchParam));

    public Task<QueryResult<IList<MessagesView>>> QueryMessagesByReceivingEndpointAndKeyword(string endpoint, string keyword, PagingInfo pagingInfo, SortInfo sortInfo, DateTimeRange? timeSentRange = null, CancellationToken cancellationToken = default) =>
        Page(messages => Search(messages.Where(message => message.ReceivingEndpointName == endpoint), keyword)
            .FilterBySentTimeRange(timeSentRange), pagingInfo, sortInfo, cancellationToken, isKeywordSearch: !string.IsNullOrWhiteSpace(keyword));

    public Task<QueryResult<IList<MessagesView>>> QueryMessagesByReceivingEndpoint(bool includeSystemMessages, string endpointName, PagingInfo pagingInfo, SortInfo sortInfo, DateTimeRange? timeSentRange = null, CancellationToken cancellationToken = default) =>
        Page(messages => messages
            .Where(message => message.ReceivingEndpointName == endpointName)
            .IncludeSystemMessagesWhere(includeSystemMessages)
            .FilterBySentTimeRange(timeSentRange), pagingInfo, sortInfo, cancellationToken);

    public Task<QueryResult<IList<MessagesView>>> QueryMessagesByConversationId(string conversationId, PagingInfo pagingInfo, SortInfo sortInfo, CancellationToken cancellationToken = default) =>
        Page(messages => messages.Where(message => message.ConversationId == conversationId), pagingInfo, sortInfo, cancellationToken);

    public async Task<MessageBodyView> GetMessageBody(string messageId, CancellationToken cancellationToken = default)
    {
        var body = await ExecuteQueryWithDbContext<BodyRow?>(async (dbContext, token) =>
        {
            IQueryable<AuditMessageEntity> candidates;
            if (AuditBodyId.TryParse(messageId, out var createdOn, out var uniqueMessageId))
            {
                candidates = dbContext.AuditMessages.Where(message => message.CreatedOn == createdOn && message.UniqueMessageId == uniqueMessageId);
            }
            else if (Guid.TryParse(messageId, out uniqueMessageId))
            {
                candidates = dbContext.AuditMessages.Where(message => message.UniqueMessageId == uniqueMessageId);
            }
            else
            {
                return null;
            }

            return await candidates
                .AsNoTracking()
                .OrderByDescending(message => message.CreatedOn)
                .ThenByDescending(message => message.Id)
                .Select(message => new BodyRow(message.CreatedOn, message.Id, message.UniqueMessageId, message.BodyState, message.BodyText, message.BodyContentType, message.BodySize))
                .FirstOrDefaultAsync(token);
        }, cancellationToken);

        if (body is null)
        {
            return MessageBodyView.NotFound();
        }

        var version = DataVersion.Compose(("row", $"{body.CreatedOn.Ticks}-{body.Id}"));

        switch (body.BodyState)
        {
            case BodyState.Stored:
                return MessageBodyView.FromString(body.BodyText!, body.BodyContentType ?? "text/plain", body.BodySize, version);
            case BodyState.None or BodyState.TooLarge:
                return MessageBodyView.NoContent();
            case BodyState.NotText:
                return MessageBodyView.NotFound();
            case BodyState.External:
                // Read outside the query so the stream is not tied to the query timeout.
                // The store can be removed after rows were written to it.
                if (bodyStorage is null)
                {
                    return MessageBodyView.NoContent();
                }

                var external = await bodyStorage.ReadBody(body.UniqueMessageId.ToString(), body.CreatedOn, cancellationToken);

                if (external is null)
                {
                    logger.LogWarning("Message body {MessageId} is marked External in audit row {RowId} created on {CreatedOn:u}, but external storage returned nothing", messageId, body.Id, body.CreatedOn);
                    return MessageBodyView.NoContent();
                }

                return MessageBodyView.FromStream(external.Stream, external.ContentType, external.BodySize, version);
            default:
                throw new InvalidOperationException($"Unknown body state {body.BodyState}");
        }
    }

    public Task<QueryResult<IList<AuditCount>>> QueryAuditCounts(string endpointName, CancellationToken cancellationToken = default) =>
        ExecuteQueryWithDbContext(async (dbContext, token) =>
        {
            var today = timeProvider.GetUtcNow().UtcDateTime.Date;
            var from = today.AddDays(-29);
            var to = today.AddDays(1);

            var ingestedFrom = from.AddDays(-1);

            var received = dbContext.AuditMessages.AsNoTracking().Where(message => message.ReceivingEndpointName == endpointName);

            var days = await received
                .Where(message => !message.IsSystemMessage
                    && message.CreatedOn >= ingestedFrom
                    && message.ProcessedAt >= from
                    && message.ProcessedAt < to)
                .GroupBy(message => message.ProcessedAt.Date)
                .Select(day => new { Date = day.Key, Count = day.LongCount() })
                .OrderBy(day => day.Date)
                .ToListAsync(token);

            List<AuditCount> counts = [.. days.Select(day => new AuditCount { UtcDate = DateTime.SpecifyKind(day.Date, DateTimeKind.Utc), Count = day.Count })];

            if (counts.Count == 0
                && !await received.AnyAsync(token)
                && await dbContext.AuditMessages.AnyAsync(message => message.SendingEndpointName == endpointName && message.CreatedOn >= ingestedFrom, token))
            {
                counts.Add(new AuditCount { UtcDate = today, Count = 0 });
            }

            return new QueryResult<IList<AuditCount>>(counts, QueryStatsInfo.Zero);
        }, cancellationToken);

    public Task<QueryResult<SagaHistory>> QuerySagaHistoryById(Guid input, CancellationToken cancellationToken = default) =>
        ExecuteQueryWithDbContext(async (dbContext, token) =>
        {
            var snapshots = await dbContext.SagaSnapshots
                .AsNoTracking()
                .Where(snapshot => snapshot.SagaId == input)
                .OrderByDescending(snapshot => snapshot.FinishTime)
                .ThenByDescending(snapshot => snapshot.CreatedOn)
                .ThenByDescending(snapshot => snapshot.Id)
                .Take(SagaHistoryCap)
                .ToListAsync(token);

            var version = DataVersion.OverRows([("changes", snapshots.Count)], snapshots, snapshot => [snapshot.CreatedOn, snapshot.Id]);

            if (snapshots.Count == 0)
            {
                return QueryResult<SagaHistory>.Empty(new QueryStatsInfo(version, 0));
            }

            var history = new SagaHistory
            {
                Id = input,
                SagaId = input,
                SagaType = snapshots[0].SagaType,
                Changes = [.. snapshots.Select(ToStateChange)]
            };

            return new QueryResult<SagaHistory>(history, new QueryStatsInfo(version, snapshots.Count));
        }, cancellationToken);

    Task<QueryResult<IList<MessagesView>>> Page(
        Func<IQueryable<AuditMessageEntity>, IQueryable<AuditMessageEntity>> filter,
        PagingInfo pagingInfo,
        SortInfo sortInfo,
        CancellationToken cancellationToken,
        bool isKeywordSearch = false) =>
        ExecuteQueryWithDbContext(async (dbContext, token) =>
        {
            var messages = filter(dbContext.AuditMessages.AsNoTracking());

            var total = await messages.Take(TotalCountCap).LongCountAsync(token);

            var page = messages
                .Sort(sortInfo)
                .Skip(pagingInfo.Offset)
                .Take(pagingInfo.PageSize);

            if (isKeywordSearch && fullTextSearch.PagesSearchByKey && sortInfo?.Sort is null or "time_sent")
            {
                // The search predicate otherwise runs against the wide rows. Paging the keys first reads each page row once, by key.
                page = page
                    .Select(message => new { message.CreatedOn, message.Id })
                    .Join(
                        dbContext.AuditMessages.AsNoTracking(),
                        key => new { key.CreatedOn, key.Id },
                        message => new { message.CreatedOn, message.Id },
                        (key, message) => message)
                    .Sort(sortInfo);
            }

            var rows = await page
                .ToMessageRows()
                .ToListAsync(token);

            IList<MessagesView> results = [.. rows.Select(row => row.ToMessagesView())];

            // Audit rows are only ever inserted or deleted, so a row's identity stands for every field the page shows.
            var version = DataVersion.OverRows([("messages", total)], rows, row => [row.CreatedOn, row.Id]);

            return new QueryResult<IList<MessagesView>>(results, new QueryStatsInfo(version, total));
        }, cancellationToken);

    IQueryable<AuditMessageEntity> Search(IQueryable<AuditMessageEntity> source, string searchTerms) =>
        string.IsNullOrWhiteSpace(searchTerms) ? source : fullTextSearch.Search(source, searchTerms);

    static SagaStateChange ToStateChange(SagaSnapshotEntity snapshot) => new()
    {
        StartTime = snapshot.StartTime,
        FinishTime = snapshot.FinishTime,
        Status = snapshot.Status,
        StateAfterChange = snapshot.StateAfterChange,
        InitiatingMessage = SagaSnapshotJson.ReadInitiatingMessage(snapshot.InitiatingMessageJson),
        OutgoingMessages = SagaSnapshotJson.ReadOutgoingMessages(snapshot.OutgoingMessagesJson),
        Endpoint = snapshot.Endpoint
    };

    sealed record BodyRow(DateTime CreatedOn, long Id, Guid UniqueMessageId, BodyState BodyState, string? BodyText, string? BodyContentType, int BodySize);
}
