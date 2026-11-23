namespace ServiceControl.CompositeViews.Messages
{
    using Persistence.Infrastructure;

    interface IApi;

    public record PagedContext(PagingInfo PagingInfo);
}
