namespace ServiceControl.Federation;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Api;
using Configuration;
using InProcess;
using Members;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Routing;

/// <summary>
/// Registration entry points used by the hosting ServiceControl primary instance, in the same way it
/// hosts the integrated ServicePulse. The host owns the cross-cutting middleware: forwarded headers,
/// CORS, authentication and authorization.
/// </summary>
public static class FederationHostingExtensions
{
    public static IServiceCollection AddServiceControlFederation(this IServiceCollection services, FederationSettings settings)
    {
        settings.Validate();

        services.AddSingleton(settings);
        services.AddSingleton<MemberRegistry>();
        services.AddSingleton<MemberGateway>();
        services.AddSingleton<OwnerCache>();
        services.AddSingleton<OwnerResolver>();
        services.AddSingleton<Federator>();
        services.AddHostedService<MemberHealthMonitor>();

        services
            .AddHttpClient(MemberGateway.HttpClientName, client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<LocalPipeline>();
        services
            .AddHttpClient(MemberGateway.LocalHttpClientName, client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(provider => ActivatorUtilities.CreateInstance<InProcessMemberHandler>(provider))
            .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan);

        return services;
    }

    /// <summary>
    /// Lets the local member's requests enter the request pipeline at this point. Call it first, before
    /// any other middleware. It also adds routing here, because WebApplication otherwise adds routing in
    /// front of the application's middleware, where a request entering at this point would never pass.
    /// For the same reason the host must add authorization explicitly after this call rather than rely
    /// on WebApplication adding it.
    /// </summary>
    public static IApplicationBuilder UseServiceControlFederationLocalMember(this IApplicationBuilder app)
    {
        var pipeline = app.ApplicationServices.GetRequiredService<LocalPipeline>();
        app.Properties[LocalMemberCapturedKey] = true;
        app.Use(next =>
        {
            pipeline.Capture(next);
            return next;
        });

        return app.UseRouting();
    }

    /// <summary>
    /// Maps both federated surfaces under their path bases. Routes a table does not list are answered
    /// by the lead member and logged, so a newer ServiceControl route keeps working rather than failing.
    /// </summary>
    public static IEndpointRouteBuilder MapServiceControlFederation(this IEndpointRouteBuilder endpoints)
    {
        var federator = endpoints.ServiceProvider.GetRequiredService<Federator>();
        var settings = federator.Settings;

        if (settings.Members.Any(m => m.Local) && endpoints is IApplicationBuilder app && !app.Properties.ContainsKey(LocalMemberCapturedKey))
        {
            throw new InvalidOperationException($"A federated instance is marked 'local', but the request pipeline was not captured. Call {nameof(UseServiceControlFederationLocalMember)} before any other middleware.");
        }

        MapSurface(endpoints, federator, settings.PrimaryPathBase, PrimaryRoutes.All, Surface.Primary);
        MapSurface(endpoints, federator, settings.MonitoringPathBase, MonitoringRoutes.All, Surface.Monitoring);

        foreach (var local in federator.Registry.All.Where(m => m.IsLocal))
        {
            MapLocalMemberNotFound(endpoints, local.BaseUri(Surface.Primary)!.AbsolutePath);
        }

        return endpoints;
    }

    /// <summary>
    /// A path under the local member's API that no controller serves would otherwise reach the federated
    /// catch-all. It gets the 404 the instance gives; its controllers win, because their routes are more specific.
    /// </summary>
    static void MapLocalMemberNotFound(IEndpointRouteBuilder endpoints, string localPath) =>
        endpoints.Map(localPath.TrimEnd('/') + "/{**unknown}", context =>
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            })
            .WithDisplayName($"Federation local member: no route under {localPath}")
            .AllowAnonymous();

    static void MapSurface(IEndpointRouteBuilder endpoints, Federator federator, string prefix, IEnumerable<FederatedRoute> routes, Surface surface)
    {
        var group = endpoints.MapGroup(prefix);

        foreach (var route in routes)
        {
            var endpoint = group.MapMethods(route.Template, route.Methods, context => RejectedAsLoop(federator, context) ? Task.CompletedTask : route.Handler(federator, context))
                .WithDisplayName($"Federation {surface} {string.Join('/', route.Methods)} {route.Template} [{route.Strategy}]");

            // The members decide what the caller may do; anonymous routes on the members stay anonymous here.
            if (route.Anonymous)
            {
                endpoint.AllowAnonymous();
            }
        }

        group.Map("{**unmapped}", context =>
        {
            if (RejectedAsLoop(federator, context))
            {
                return Task.CompletedTask;
            }

            federator.Logger.LogWarning("No federation strategy for {Method} {Path}; answering from the lead member", context.Request.Method, context.Request.Path);
            return federator.Lead(context, surface);
        });
    }

    /// <summary>
    /// Answers 508 when a federation sent the request: a member's URL that reaches a federated API, its
    /// own or another, would aggregate federations instead of instances.
    /// </summary>
    static bool RejectedAsLoop(Federator federator, HttpContext context)
    {
        if (!context.Request.Headers.ContainsKey(MemberGateway.FederatedRequestHeader))
        {
            return false;
        }

        federator.Logger.LogError("A federation sent {Method} {Path} to a federated API. Point every federated instance's api_uri at an instance API, such as a federating instance's /api/instance/", context.Request.Method, context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status508LoopDetected;
        return true;
    }

    public static IReadOnlyList<FederatedRoute> AllRoutes => [.. PrimaryRoutes.All.Concat(MonitoringRoutes.All)];

    const string LocalMemberCapturedKey = "ServiceControl.Federation.LocalMemberCaptured";
}
