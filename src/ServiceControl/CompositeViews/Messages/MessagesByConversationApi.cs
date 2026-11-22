namespace ServiceControl.CompositeViews.Messages
{
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using Persistence;
    using Persistence.Infrastructure;

    public record MessagesByConversationContext(
        PagingInfo PagingInfo,
        SortInfo SortInfo,
        bool IncludeSystemMessages,
        string ConversationId)
        : ScatterGatherApiMessageViewWithSystemMessagesContext(PagingInfo, SortInfo, IncludeSystemMessages);

    public class MessagesByConversationApi(IMessagesViewDataStore dataStore) : IApi
    {
        public Task<QueryResult<IList<MessagesView>>> Execute(MessagesByConversationContext input, CancellationToken cancellationToken = default) =>
            dataStore.GetAllMessagesByConversation(input.ConversationId, input.PagingInfo, input.SortInfo, input.IncludeSystemMessages, cancellationToken);
    }
}
