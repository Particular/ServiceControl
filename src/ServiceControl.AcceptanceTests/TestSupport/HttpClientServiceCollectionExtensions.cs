namespace ServiceControl.AcceptanceTests.TestSupport;

using System;
using System.Net.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ServiceBus.Management.Infrastructure.Settings;

static class HttpClientServiceCollectionExtensions
{
    /// <summary>
    /// Registers a handler factory per remote instance, keyed by its instance id, that reaches this instance's
    /// test server. A test that hosts the remote instance registers its own factory under the same key.
    /// </summary>
    public static void AddHttpClientDefaultsOverrides(this IServiceCollection services, Settings settings)
    {
        foreach (var remoteInstance in settings.RemoteInstances)
        {
            services.AddKeyedSingleton<Func<HttpMessageHandler>>(remoteInstance.InstanceId, (provider, _) => () => provider.GetRequiredService<TestServer>().CreateHandler());
        }
    }
}
