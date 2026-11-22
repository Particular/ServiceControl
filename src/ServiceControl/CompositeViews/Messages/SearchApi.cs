namespace ServiceControl.CompositeViews.Messages
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Persistence;
    using Persistence.Infrastructure;

    public record SearchApiContext(
        PagingInfo PagingInfo,
        SortInfo SortInfo,
        string SearchQuery,
        DateTimeRange TimeSentRange = null)
        : ScatterGatherApiMessageViewContext(PagingInfo, SortInfo, TimeSentRange);

    public class SearchApi(IMessagesViewDataStore dataStore) : IApi
    {
        public Task<QueryResult<IList<MessagesView>>> Execute(SearchApiContext input, CancellationToken cancellationToken = default) =>
            dataStore.GetAllMessagesForSearch(input.SearchQuery, input.PagingInfo, input.SortInfo, input.TimeSentRange, cancellationToken);
    }
}
