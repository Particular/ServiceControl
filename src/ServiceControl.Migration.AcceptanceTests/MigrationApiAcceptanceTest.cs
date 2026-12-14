namespace ServiceControl.Migration.AcceptanceTests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading.Tasks;
using NUnit.Framework;
using ServiceControl.AcceptanceTesting;
using ServiceControl.AcceptanceTesting.OpenIdConnect;
using ServiceControl.Api.Contracts;
using ServiceControl.EventLog;
using ServiceControl.Infrastructure.Auth;
using ServiceControl.Infrastructure.WebApi;

abstract class MigrationApiAcceptanceTest : MigrationAcceptanceTest
{
    protected const string StatusUrl = "api/migration";
    protected const string CancelRequestedSetting = "Migration/BackgroundCopyCancelRequested";

    const string Audience = "api://servicecontrol-migration-tests";

    static MockOidcServer oidcServer;
    static OpenIdConnectTestConfiguration oidcConfiguration;

    protected string ReaderToken { get; private set; }

    // The settings read these variables in the base SetUp, which runs before any SetUp of a derived fixture.
    [OneTimeSetUp]
    public static void EnableRoleBasedAuthorization()
    {
        oidcServer = new MockOidcServer(audience: Audience);
        oidcServer.Start();

        oidcConfiguration = new OpenIdConnectTestConfiguration(ServiceControlInstanceType.Primary)
            .WithConfigurationValidationDisabled()
            .WithAuthenticationEnabled()
            .WithRoleBasedAuthorizationEnabled()
            .WithAuthority(oidcServer.Authority)
            .WithAudience(Audience)
            .WithRequireHttpsMetadata(false);
    }

    [OneTimeTearDown]
    public static void DisableRoleBasedAuthorization()
    {
        oidcConfiguration?.Dispose();
        oidcServer?.Dispose();
    }

    [SetUp]
    public void CallAsAnAdministrator()
    {
        HttpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TokenFor(RolePermissions.Admin));
        ReaderToken = TokenFor(RolePermissions.Reader);
    }

    static string TokenFor(string role) => oidcServer.GenerateToken(subject: $"migration-{role}", additionalClaims: [new Claim("roles", role)]);

    protected async Task<StatusRead> GetStatus(string token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, StatusUrl);
        Authorize(request, token);

        using var response = await HttpClient.SendAsync(request);
        var etag = response.Headers.ETag?.ToString();

        return response.StatusCode == HttpStatusCode.OK
            ? new StatusRead(response.StatusCode, etag, await response.Content.ReadFromJsonAsync<MigrationStatus>(SerializerOptions.Default))
            : new StatusRead(response.StatusCode, etag, null);
    }

    protected async Task<MigrationStatus> Status()
    {
        var read = await GetStatus();
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"GET {StatusUrl} answers every caller who may view the migration");
        return read.Status;
    }

    protected async Task<Answer<MigrationActionResponse>> Cancel()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{StatusUrl}/cancel");

        using var response = await HttpClient.SendAsync(request);
        return await AnswerFrom<MigrationActionResponse>(response);
    }

    protected async Task<Answer<MigrationActionResponse>> Acknowledge()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{StatusUrl}/acknowledge");

        using var response = await HttpClient.SendAsync(request);
        return await AnswerFrom<MigrationActionResponse>(response);
    }

    protected async Task<Answer<MigrationActionResponse>> ActOn(string categoryId, MigrationAction action, string token = null, DateTime? copiesFrom = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{StatusUrl}/categories/{categoryId}/{action.ToString().ToLowerInvariant()}");
        Authorize(request, token);

        if (copiesFrom is not null)
        {
            request.Content = JsonContent.Create(new MigrationStartRequest { CopiesFrom = copiesFrom }, options: SerializerOptions.Default);
        }

        using var response = await HttpClient.SendAsync(request);
        return await AnswerFrom<MigrationActionResponse>(response);
    }

    protected async Task<Answer<MigrationCopiesFromResponse>> ChangeCopiesFrom(string categoryId, DateTime? copiesFrom)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{StatusUrl}/categories/{categoryId}/copies-from")
        {
            Content = JsonContent.Create(new MigrationCopiesFromRequest { CopiesFrom = copiesFrom }, options: SerializerOptions.Default)
        };

        using var response = await HttpClient.SendAsync(request);
        return await AnswerFrom<MigrationCopiesFromResponse>(response);
    }

    // Returns what it read when the time is up, so a missing item fails on the test's assertion rather than on a timeout.
    protected async Task<IReadOnlyList<EventLogItemView>> MigrationEventLogItems(string eventTypeToWaitFor)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        List<EventLogItemView> items;

        do
        {
            items = (await HttpClient.GetFromJsonAsync<List<EventLogItemView>>("api/eventlogitems", SerializerOptions.Default))
                .Where(item => item.Category == "Migration")
                .ToList();

            if (items.Any(item => item.EventType == eventTypeToWaitFor))
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
        while (DateTime.UtcNow < deadline);

        return items;
    }

    protected static MigrationCategoryStatus Category(MigrationStatus status, string categoryId) =>
        status.Categories.SingleOrDefault(category => category.CategoryId == categoryId)
        ?? throw new AssertionException($"The status lists no category {categoryId}.");

    static void Authorize(HttpRequestMessage request, string token)
    {
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    static async Task<Answer<T>> AnswerFrom<T>(HttpResponseMessage response) where T : class
    {
        var json = response.Content.Headers.ContentType?.MediaType == "application/json";
        return new Answer<T>(response.StatusCode, json ? await response.Content.ReadFromJsonAsync<T>(SerializerOptions.Default) : null);
    }

    protected sealed record StatusRead(HttpStatusCode StatusCode, string ETag, MigrationStatus Status);

    protected sealed record Answer<T>(HttpStatusCode StatusCode, T Body);
}
