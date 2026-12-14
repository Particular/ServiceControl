namespace ServiceControl.AcceptanceTests.RavenDB.Migration;

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AcceptanceTesting;
using AcceptanceTesting.OpenIdConnect;
using NServiceBus.AcceptanceTesting;
using NUnit.Framework;
using ServiceControl.Api.Contracts;
using ServiceControl.Infrastructure.Api;
using ServiceControl.Infrastructure.Auth;

[NonParallelizable]
class When_the_migration_api_is_called_on_a_ravendb_primary : AcceptanceTest
{
    const string Audience = "api://test-audience";

    static readonly string[] ChangeRoutes =
    [
        "POST /api/migration/categories/{categoryId}/start",
        "POST /api/migration/categories/{categoryId}/pause",
        "POST /api/migration/categories/{categoryId}/resume",
        "POST /api/migration/categories/{categoryId}/retry",
        "POST /api/migration/categories/{categoryId}/abandon",
        "POST /api/migration/cancel",
        "PUT /api/migration/categories/{categoryId}/copies-from"
    ];

    MockOidcServer oidcServer;
    OpenIdConnectTestConfiguration configuration;

    [SetUp]
    public void EnableRoleBasedAuthorization()
    {
        oidcServer = new MockOidcServer(audience: Audience);
        oidcServer.Start();

        configuration = new OpenIdConnectTestConfiguration(ServiceControlInstanceType.Primary)
            .WithConfigurationValidationDisabled()
            .WithAuthenticationEnabled()
            .WithRoleBasedAuthorizationEnabled()
            .WithAuthority(oidcServer.Authority)
            .WithAudience(Audience)
            .WithRequireHttpsMetadata(false);
    }

    [TearDown]
    public void DisableRoleBasedAuthorization()
    {
        configuration?.Dispose();
        oidcServer?.Dispose();
    }

    [Test]
    public async Task The_status_is_none_every_change_is_not_supported_and_only_an_administrator_is_offered_the_changes()
    {
        HttpStatusCode statusCode = default;
        string etag = null;
        MigrationStatus status = null;
        (string Route, HttpStatusCode StatusCode, MigrationActionOutcome? Outcome, string Reason, bool HasStatus)[] actions = null;
        (HttpStatusCode StatusCode, MigrationCopiesFromResponse Body) change = default;
        string[] adminRoutes = null;
        string[] readerRoutes = null;

        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var admin = TokenFor(RolePermissions.Admin);
        var reader = TokenFor(RolePermissions.Reader);

        await Define<Context>()
            .Do("Read the migration status", async _ =>
            {
                using var read = await Send(HttpMethod.Get, "/api/migration", admin, cancellationToken);
                statusCode = read.StatusCode;
                etag = read.Headers.ETag?.ToString();
                status = await read.Content.ReadFromJsonAsync<MigrationStatus>(SerializerOptions, cancellationToken);
                return true;
            })
            .Do("Try every action on the background copy", async _ =>
            {
                actions = await Task.WhenAll(new[] { "categories/EventLog/start", "categories/EventLog/pause", "categories/EventLog/resume", "categories/EventLog/retry", "categories/EventLog/abandon", "cancel" }.Select(async action =>
                {
                    using var response = await Send(HttpMethod.Post, $"/api/migration/{action}", admin, cancellationToken);
                    var body = await response.Content.ReadFromJsonAsync<MigrationActionResponse>(SerializerOptions, cancellationToken);
                    return (action, response.StatusCode, (MigrationActionOutcome?)body?.Outcome, body?.Reason, body?.Status is not null);
                }));
                return true;
            })
            .Do("Try to change the date the event log copies from", async _ =>
            {
                using var put = await Send(HttpMethod.Put, "/api/migration/categories/EventLog/copies-from", admin, cancellationToken,
                    JsonContent.Create(new MigrationCopiesFromRequest { CopiesFrom = DateTime.UtcNow.Date.AddDays(-1) }, options: SerializerOptions));
                change = (put.StatusCode, await put.Content.ReadFromJsonAsync<MigrationCopiesFromResponse>(SerializerOptions, cancellationToken));
                return true;
            })
            .Do("List the routes an administrator is offered", async _ =>
            {
                adminRoutes = await MyRoutes(admin, cancellationToken);
                return true;
            })
            .Do("List the routes a reader is offered", async _ =>
            {
                readerRoutes = await MyRoutes(reader, cancellationToken);
                return true;
            })
            .Done(_ => true)
            .Run();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(statusCode, Is.EqualTo(HttpStatusCode.OK), "ServicePulse polls the status on every primary, so a RavenDB primary answers it");
            Assert.That(etag, Is.Not.Null, "phase none still carries a version");
            Assert.That(status.Phase, Is.EqualTo(MigrationPhase.None), "a RavenDB primary keeps no checkpoint rows");
            Assert.That(status.AvailableActions, Is.Empty);
            Assert.That(status.Categories, Is.Empty);

            foreach (var (route, actionStatusCode, outcome, reason, hasStatus) in actions)
            {
                Assert.That(actionStatusCode, Is.EqualTo(HttpStatusCode.NotImplemented), $"POST /api/migration/{route} has no checkpoint store to act on");
                Assert.That(outcome, Is.EqualTo(MigrationActionOutcome.NotSupported), route);
                Assert.That(reason, Is.EqualTo(MigrationApi.NotSupportedReason), route);
                Assert.That(hasStatus, Is.False, $"{route} has no status to report without a checkpoint store");
            }

            Assert.That(change.StatusCode, Is.EqualTo(HttpStatusCode.NotImplemented), "a date change has no checkpoint row to store the date on");
            Assert.That(change.Body.Outcome, Is.EqualTo(MigrationCopiesFromOutcome.NotSupported));
            Assert.That(change.Body.Reason, Is.EqualTo(MigrationApi.NotSupportedReason));
            Assert.That(change.Body.Status, Is.Null);

            Assert.That(adminRoutes, Is.SupersetOf(ChangeRoutes.Prepend("GET /api/migration")), "an administrator holds error:migration:view and error:migration:manage");
            Assert.That(readerRoutes, Does.Contain("GET /api/migration"), "a reader holds error:migration:view");
            Assert.That(readerRoutes.Intersect(ChangeRoutes), Is.Empty, "a reader lacks error:migration:manage");
        }
    }

    async Task<string[]> MyRoutes(string token, CancellationToken cancellationToken)
    {
        using var response = await Send(HttpMethod.Get, "/api/my/routes", token, cancellationToken);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)).RootElement;

        return [.. root.GetProperty("routes").EnumerateArray().Select(entry => $"{entry.GetProperty("method").GetString()} {entry.GetProperty("url_template").GetString()}")];
    }

    async Task<HttpResponseMessage> Send(HttpMethod method, string url, string token, CancellationToken cancellationToken, HttpContent content = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await HttpClient.SendAsync(request, cancellationToken);
    }

    string TokenFor(string role) => oidcServer.GenerateToken(additionalClaims: [new Claim("roles", role)]);

    class Context : ScenarioContext, ISequenceContext
    {
        public int Step { get; set; }
    }
}
