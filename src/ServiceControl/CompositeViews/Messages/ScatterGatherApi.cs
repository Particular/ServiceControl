namespace ServiceControl.CompositeViews.Messages
{
    using Persistence.Infrastructure;

    interface IApi;

    public record ScatterGatherContext(PagingInfo PagingInfo);
}
