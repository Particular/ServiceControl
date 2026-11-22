namespace ServiceControl.MultiInstance.AcceptanceTests.TestSupport
{
    using System;
    using System.Collections.Concurrent;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.DependencyInjection;
    using ServiceBus.Management.Infrastructure.Settings;

    /// <summary>
    /// Sends the federation's requests to a federated audit instance through the handler a test registered for
    /// that remote instance, so they reach its test server, or the failure a test simulates, as the primary's own requests do.
    /// </summary>
    sealed class RemoteInstanceRoutingHandler(IServiceProvider provider, RemoteInstanceSetting[] remoteInstances) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
        {
            var target = request.RequestUri!.ToString();
            var remote = remoteInstances.FirstOrDefault(r => target.StartsWith(r.BaseAddress, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"No remote instance is registered for {target}.");

            var invoker = invokers.GetOrAdd(remote.InstanceId, instanceId => new HttpMessageInvoker(provider.GetRequiredKeyedService<Func<HttpMessageHandler>>(instanceId)()));
            return invoker.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var invoker in invokers.Values)
                {
                    invoker.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        readonly ConcurrentDictionary<string, HttpMessageInvoker> invokers = new();
    }
}
