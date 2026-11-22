namespace ServiceControl.CompositeViews.Messages
{
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Api.Contracts;
    using Infrastructure.Auth;
    using Infrastructure.WebApi;
    using Microsoft.AspNetCore.Authorization;
    using Microsoft.AspNetCore.Http;
    using Microsoft.AspNetCore.Mvc;
    using Operations.BodyStorage;
    using Persistence.Infrastructure;

    // All routes matching `messages/*` must be in this controller as WebAPI cannot figure out the overlapping routes
    // from `messages/{*catchAll}` if they're in separate controllers.
    [ApiController]
    [Route("api")]
    public class GetMessagesController(
        IBodyStorage bodyStorage,
        GetAllMessagesApi allMessagesApi,
        GetAllMessagesForEndpointApi allMessagesForEndpointApi,
        SearchApi api,
        SearchEndpointApi endpointApi)
        : ControllerBase
    {
        [Authorize(Policy = Permissions.ErrorMessagesView)]
        [Route("messages")]
        [HttpGet]
        public async Task<IList<MessagesView>> Messages([FromQuery] PagingInfo pagingInfo,
            [FromQuery] SortInfo sortInfo,
            [FromQuery(Name = "include_system_messages")]
            bool includeSystemMessages, CancellationToken cancellationToken = default)
        {
            QueryResult<IList<MessagesView>> result = await allMessagesApi.Execute(
                new ScatterGatherApiMessageViewWithSystemMessagesContext(pagingInfo, sortInfo, includeSystemMessages),
                cancellationToken);

            Response.WithQueryStatsAndPagingInfo(result.QueryStats, pagingInfo);
            return result.Results;
        }

        [Authorize(Policy = Permissions.ErrorMessagesView)]
        [Route("endpoints/{endpoint}/messages")]
        [HttpGet]
        public async Task<IList<MessagesView>> MessagesForEndpoint([FromQuery] PagingInfo pagingInfo,
            [FromQuery] SortInfo sortInfo,
            [FromQuery(Name = "include_system_messages")]
            bool includeSystemMessages, string endpoint, CancellationToken cancellationToken = default)
        {
            QueryResult<IList<MessagesView>> result = await allMessagesForEndpointApi.Execute(
                new AllMessagesForEndpointContext(pagingInfo, sortInfo, includeSystemMessages, endpoint),
                cancellationToken);

            Response.WithQueryStatsAndPagingInfo(result.QueryStats, pagingInfo);
            return result.Results;
        }

        [Authorize(Policy = Permissions.ErrorMessagesView)]
        [Route("messages/{id}/body")]
        [HttpGet]
        public async Task<IActionResult> Get(string id, CancellationToken cancellationToken = default)
        {
            var result = await bodyStorage.TryFetch(id, cancellationToken);

            if (result.State == MessageBodyState.NotFound)
            {
                return NotFound();
            }

            if (result.State is MessageBodyState.Empty or MessageBodyState.Unavailable)
            {
                return NoContent();
            }

            Response.WithEtag(result.Content.Version);
            return File(result.Content.Stream, result.Content.ContentType ?? "text/*");
        }

        [Authorize(Policy = Permissions.ErrorMessagesView)]
        [Route("messages/search")]
        [HttpGet]
        public async Task<IList<MessagesView>> Search([FromQuery] PagingInfo pagingInfo, [FromQuery] SortInfo sortInfo,
            string q, CancellationToken cancellationToken = default)
        {
            QueryResult<IList<MessagesView>> result = await api.Execute(new SearchApiContext(pagingInfo, sortInfo, q),
                cancellationToken);

            Response.WithQueryStatsAndPagingInfo(result.QueryStats, pagingInfo);
            return result.Results;
        }

        [Authorize(Policy = Permissions.ErrorMessagesView)]
        [Route("messages/search/{keyword}")]
        [HttpGet]
        public async Task<IList<MessagesView>> SearchByKeyWord([FromQuery] PagingInfo pagingInfo,
            [FromQuery] SortInfo sortInfo, string keyword, CancellationToken cancellationToken = default)
        {
            QueryResult<IList<MessagesView>> result = await api.Execute(
                new SearchApiContext(pagingInfo, sortInfo, keyword?.Replace("/", @"\")),
                cancellationToken);

            Response.WithQueryStatsAndPagingInfo(result.QueryStats, pagingInfo);
            return result.Results;
        }

        [Authorize(Policy = Permissions.ErrorMessagesView)]
        [Route("endpoints/{endpoint}/messages/search")]
        [HttpGet]
        public async Task<IList<MessagesView>> Search([FromQuery] PagingInfo pagingInfo, [FromQuery] SortInfo sortInfo,
            string endpoint, string q, CancellationToken cancellationToken = default)
        {
            QueryResult<IList<MessagesView>> result = await endpointApi.Execute(
                new SearchEndpointContext(pagingInfo, sortInfo, Keyword: q, Endpoint: endpoint), cancellationToken);

            Response.WithQueryStatsAndPagingInfo(result.QueryStats, pagingInfo);
            return result.Results;
        }

        [Authorize(Policy = Permissions.ErrorMessagesView)]
        [Route("endpoints/{endpoint}/messages/search/{keyword}")]
        [HttpGet]
        public async Task<IList<MessagesView>> SearchByKeyword([FromQuery] PagingInfo pagingInfo,
            [FromQuery] SortInfo sortInfo, string endpoint, string keyword, CancellationToken cancellationToken = default)
        {
            QueryResult<IList<MessagesView>> result = await endpointApi.Execute(
                new SearchEndpointContext(pagingInfo, sortInfo, Keyword: keyword, Endpoint: endpoint), cancellationToken);

            Response.WithQueryStatsAndPagingInfo(result.QueryStats, pagingInfo);
            return result.Results;
        }
    }
}