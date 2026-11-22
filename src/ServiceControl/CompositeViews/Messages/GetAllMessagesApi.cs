namespace ServiceControl.CompositeViews.Messages
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Persistence;
    using Persistence.Infrastructure;

    public class GetAllMessagesApi(IMessagesViewDataStore dataStore) : IApi
    {
        public Task<QueryResult<IList<MessagesView>>> Execute(ScatterGatherApiMessageViewWithSystemMessagesContext input, CancellationToken cancellationToken = default) =>
            dataStore.GetAllMessages(input.PagingInfo, input.SortInfo, input.IncludeSystemMessages, input.TimeSentRange, cancellationToken);
    }
}
