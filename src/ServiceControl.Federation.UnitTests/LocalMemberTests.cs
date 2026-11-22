namespace ServiceControl.Federation.UnitTests;

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NUnit.Framework;

/// <summary>
/// Runs a host that federates itself as a local member: the federation's requests to that member
/// re-enter the host's own pipeline in process instead of going over HTTP.
/// </summary>
[TestFixture]
[NonParallelizable]
class LocalMemberTests
{
    [SetUp]
    public async Task SetUp()
    {
        innerRequests.Clear();
        host = await StartHost();
        client = new HttpClient { BaseAddress = new Uri(Address(host)) };
    }

    [TearDown]
    public async Task TearDown()
    {
        client.Dispose();
        await host.DisposeAsync();
    }

    [Test]
    public async Task A_plain_request_passes_the_middleware_after_the_capture_point()
    {
        var response = await client.GetAsync("api/connection");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(body["source"]!.GetValue<string>(), Is.EqualTo("local"));
            Assert.That(response.Headers.GetValues("X-Started").Single(), Is.EqualTo("local"), "OnStarting callbacks registered by inner middleware run");
            Assert.That(innerRequests, Has.Member("GET localhost /api/instance/connection"), "the request carries the local member's api_uri host and path");
        }
    }

    [Test]
    public async Task A_request_body_reaches_the_local_endpoint()
    {
        var response = await client.PostAsync("api/license/amendDetails", new StringContent("{\"amend\":true}", Encoding.UTF8, "application/json"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("echo:application/json; charset=utf-8:{\"amend\":true}"));
        }
    }

    [Test]
    public async Task A_large_body_is_streamed_back()
    {
        var response = await client.GetAsync("api/messages/m1/body", HttpCompletionOption.ResponseHeadersRead);
        var bytes = await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/octet-stream"));
            Assert.That(bytes, Is.EqualTo(LargeBody));
        }
    }

    [Test]
    public async Task Paged_lists_keep_their_headers()
    {
        var response = await client.GetAsync("api/errors?per_page=2");
        var rows = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(rows.Select(r => r!["id"]!.GetValue<string>()), Is.EqualTo(new[] { "e1", "e2" }));
            Assert.That(response.Headers.GetValues("Total-Count").Single(), Is.EqualTo("3"));
        }
    }

    [Test]
    public async Task Authorization_is_decided_by_the_local_endpoint()
    {
        var anonymous = await client.GetAsync("api/license/details");

        using var request = new HttpRequestMessage(HttpMethod.Get, "api/license/details");
        request.Headers.Authorization = new AuthenticationHeaderValue(TestAuthentication.SchemeName, "alice");
        var authenticated = await client.SendAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "the inner challenge is relayed");
            Assert.That(authenticated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await authenticated.Content.ReadAsStringAsync(), Is.EqualTo("licensed to alice"));
        }
    }

    [Test]
    public async Task An_exception_in_the_local_endpoint_is_a_failed_member()
    {
        var response = await client.GetAsync("api/edit/config");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadGateway), "the local member answered 500, as a remote member would");
            Assert.That(response.Headers.GetValues("X-Particular-Incomplete-Results").Single(), Does.EndWith(":error"));
        }
    }

    [Test]
    public async Task The_first_health_probe_reaches_the_local_member()
    {
        var member = host.Services.GetRequiredService<Members.MemberRegistry>().All.Single();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (member.Version(Members.Surface.Primary) == null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(member.Version(Members.Surface.Primary), Is.EqualTo("6.12.0"));
            Assert.That(member.IsUnavailable(Members.Surface.Primary), Is.False);
        }
    }

    [Test]
    public async Task Route_templates_are_reported_as_a_client_addresses_them()
    {
        var body = JsonNode.Parse(await client.GetStringAsync("api/my/routes"))!;

        Assert.That(body["routes"]!.AsArray().Select(r => r!["url_template"]!.GetValue<string>()), Is.EqualTo(new[] { "/api/errors", "/api/errors/{id}/retry" }));
    }

    [Test]
    public async Task A_federated_request_that_reaches_a_federated_api_is_a_loop()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/errors");
        request.Headers.Add(Members.MemberGateway.FederatedRequestHeader, "1");
        var response = await client.SendAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo((HttpStatusCode)508));
            Assert.That(innerRequests, Has.None.EndsWith("/api/instance/errors"), "the federation did not call any member");
        }
    }

    [Test]
    public async Task An_unknown_instance_route_is_not_found()
    {
        var response = await client.GetAsync("api/instance/unknown");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(innerRequests, Has.None.Contains("/api/instance/instance/"), "the federation did not take the request");
        }
    }

    [Test]
    public async Task An_unknown_federated_route_gets_the_local_members_404()
    {
        var response = await client.GetAsync("api/not-a-route");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public void A_local_member_without_a_captured_pipeline_fails_at_startup()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddServiceControlFederation(Settings());
        var app = builder.Build();

        Assert.That(() => app.MapServiceControlFederation(), Throws.InvalidOperationException.With.Message.Contains(nameof(FederationHostingExtensions.UseServiceControlFederationLocalMember)));
    }

    static FederationSettings Settings() => new()
    {
        DisplayName = "Local federation under test",
        MemberTimeout = TimeSpan.FromSeconds(5),
        HealthProbeInterval = TimeSpan.FromHours(1),
        Members = [.. FederationSettings.ParseMembers("""[{ "key": "local", "local": true }]""")]
    };

    async Task<WebApplication> StartHost()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddServiceControlFederation(Settings());
        builder.Services.AddAuthentication(TestAuthentication.SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuthentication>(TestAuthentication.SchemeName, null);
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseServiceControlFederationLocalMember();
        app.Use((context, next) =>
        {
            innerRequests.Enqueue($"{context.Request.Method} {context.Request.Host} {context.Request.Path}");
            context.Response.OnStarting(() =>
            {
                context.Response.Headers["X-Started"] = "local";
                return Task.CompletedTask;
            });
            return next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapServiceControlFederation();

        app.MapGet("/api/instance/", (HttpContext context) =>
        {
            context.Response.Headers["X-Particular-Version"] = "6.12.0";
            return Results.Json(new { name = "local" });
        });
        app.MapGet("/api/instance/my/routes", () => Results.Json(new
        {
            roles = Array.Empty<string>(),
            routes = new[] { new { method = "GET", url_template = "/api/instance/errors" }, new { method = "POST", url_template = "/api/instance/errors/{id}/retry" } }
        }));
        app.MapGet("/api/instance/connection", () => Results.Json(new { source = "local" }));
        app.MapPost("/api/instance/license/amendDetails", async (HttpRequest request) =>
        {
            using var reader = new System.IO.StreamReader(request.Body);
            return Results.Text($"echo:{request.ContentType}:{await reader.ReadToEndAsync()}");
        });
        app.MapGet("/api/instance/messages/{id}/body", async (HttpContext context) =>
        {
            context.Response.ContentType = "application/octet-stream";
            for (var offset = 0; offset < LargeBody.Length; offset += 64 * 1024)
            {
                await context.Response.Body.WriteAsync(LargeBody.AsMemory(offset, Math.Min(64 * 1024, LargeBody.Length - offset)));
                await context.Response.Body.FlushAsync();
            }
        });
        app.MapGet("/api/instance/errors", (HttpContext context) =>
        {
            context.Response.Headers["Total-Count"] = "3";
            return Results.Json(new[] { new { id = "e1", time_of_failure = "2024-01-03T00:00:00Z" }, new { id = "e2", time_of_failure = "2024-01-02T00:00:00Z" } });
        });
        app.MapGet("/api/instance/license/details", (ClaimsPrincipal user) => Results.Text($"licensed to {user.Identity!.Name}")).RequireAuthorization();
        app.MapGet("/api/instance/edit/config", IResult () => throw new InvalidOperationException("Simulated failure"));

        await app.StartAsync();
        return app;
    }

    static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/";

    static readonly byte[] LargeBody = [.. Enumerable.Range(0, 1024 * 1024).Select(i => (byte)(i % 251))];

    readonly ConcurrentQueue<string> innerRequests = new();
    WebApplication host = null!;
    HttpClient client = null!;

    sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith(SchemeName + " ", StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, header[(SchemeName.Length + 1)..])], SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
