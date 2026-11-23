namespace ServiceControl.CompositeViews.Messages
{
    using Persistence.Infrastructure;

    public record MessageViewWithSystemMessagesContext(
        PagingInfo PagingInfo,
        SortInfo SortInfo,
        bool IncludeSystemMessages,
        DateTimeRange TimeSentRange = null) : MessageViewContext(PagingInfo, SortInfo, TimeSentRange);

    public record MessageViewContext(PagingInfo PagingInfo, SortInfo SortInfo, DateTimeRange TimeSentRange = null) : PagedContext(PagingInfo);
}
