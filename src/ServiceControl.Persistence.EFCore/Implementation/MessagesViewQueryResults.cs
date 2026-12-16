namespace ServiceControl.Persistence.EFCore.Implementation;

using Microsoft.EntityFrameworkCore;
using ServiceControl.CompositeViews.Messages;
using ServiceControl.Persistence.EFCore.Entities;
using ServiceControl.Persistence.EFCore.Infrastructure;
using ServiceControl.Persistence.Infrastructure;

static class MessagesViewQueryResults
{
    public static async Task<QueryResult<IList<MessagesView>>> ToPagedMessagesResult(this IQueryable<FailedMessageEntity> source, PagingInfo pagingInfo, SortInfo sortInfo, IQueryable<FailedMessageEntity>? unfilteredSource = null, CancellationToken cancellationToken = default)
    {
        var total = await source.LongCountAsync(cancellationToken);

        var page = source
            .SortMessages(sortInfo)
            .Page(pagingInfo);

        if (unfilteredSource is not null)
        {
            // Keep the response payload out of the sort so SQL Server can fetch it after paging.
            page = page
                .Select(message => message.UniqueMessageId)
                .Join(unfilteredSource, key => key, message => message.UniqueMessageId, (key, message) => message)
                .SortMessages(sortInfo);
        }

        var entities = await page.ToListAsync(cancellationToken);

        IList<MessagesView> results = [.. entities.Select(entity => entity.ToMessagesView())];

        return new QueryResult<IList<MessagesView>>(results, entities.ToQueryStatsInfo(total));
    }
}
