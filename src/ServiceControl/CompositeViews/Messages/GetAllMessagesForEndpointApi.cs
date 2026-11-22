namespace ServiceControl.CompositeViews.Messages
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Persistence;
    using Persistence.Infrastructure;

    public record AllMessagesForEndpointContext(
        PagingInfo PagingInfo,
        SortInfo SortInfo,
        bool IncludeSystemMessages,
        string EndpointName,
        DateTimeRange TimeSentRange = null)
        : ScatterGatherApiMessageViewWithSystemMessagesContext(PagingInfo, SortInfo, IncludeSystemMessages, TimeSentRange);

    public class GetAllMessagesForEndpointApi(IMessagesViewDataStore dataStore) : IApi
    {
        public Task<QueryResult<IList<MessagesView>>> Execute(AllMessagesForEndpointContext input, CancellationToken cancellationToken = default) =>
            dataStore.GetAllMessagesForEndpoint(input.EndpointName, input.PagingInfo, input.SortInfo, input.IncludeSystemMessages, input.TimeSentRange, cancellationToken);
    }
}
