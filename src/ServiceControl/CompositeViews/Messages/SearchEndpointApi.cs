namespace ServiceControl.CompositeViews.Messages
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Persistence;
    using Persistence.Infrastructure;

    public record SearchEndpointContext(
        PagingInfo PagingInfo,
        SortInfo SortInfo,
        string Keyword,
        string Endpoint,
        DateTimeRange TimeSentRange = null)
        : ScatterGatherApiMessageViewContext(PagingInfo, SortInfo, TimeSentRange);

    public class SearchEndpointApi(IMessagesViewDataStore dataStore) : IApi
    {
        public Task<QueryResult<IList<MessagesView>>> Execute(SearchEndpointContext input, CancellationToken cancellationToken = default) =>
            dataStore.SearchEndpointMessages(input.Endpoint, input.Keyword, input.PagingInfo, input.SortInfo, input.TimeSentRange, cancellationToken);
    }
}
