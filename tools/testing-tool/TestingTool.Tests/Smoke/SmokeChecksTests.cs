using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NServiceBus;
using NUnit.Framework;
using TestingTool.Smoke;

namespace TestingTool.Tests.Smoke;

public class SmokeChecksTests
{
    const string RunId = "smoke-test0001";

    FakeMessageSession session = null!;
    SmokeObservations observations = null!;

    [SetUp]
    public void SetUp()
    {
        session = new FakeMessageSession();
        observations = new SmokeObservations();
    }

    SmokeChecks CreateChecks(Func<HttpRequestMessage, HttpResponseMessage> serviceControl, TimeSpan? retryTimeout = null) =>
        new(new SmokeApiClient(new HttpClient(new FakeHttpHandler(serviceControl)) { BaseAddress = new Uri("http://sc.test") }),
            new SmokeMonitoringClient(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Json("[]"))) { BaseAddress = new Uri("http://monitoring.test") }),
            session,
            observations,
            Options.Create(new TestingToolOptions()),
            new ConfigurationBuilder().Build())
        {
            RetryTimeout = retryTimeout ?? TimeSpan.FromMilliseconds(100)
        };

    static SmokeContext Context() => new(RunId, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(100));

    static async Task Run(SmokeChecks checks, string id, SmokeContext context)
    {
        try
        {
            await checks.Create().Single(c => c.Id == id).Run!(context, CancellationToken.None);
        }
        finally
        {
            foreach (var cleanup in context.Cleanups.Reverse())
            {
                await cleanup(CancellationToken.None);
            }
        }
    }

    [Test]
    public void Audit_check_fails_without_a_remote_audit_instance()
    {
        var checks = CreateChecks(_ => FakeHttpHandler.Json("[]"));

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "audit-ingestion-fulltext", Context()));

        Assert.That(ex!.Message, Does.Contain("no remote audit instance"));
    }

    [Test]
    public void Audit_check_ignores_search_hits_for_other_messages()
    {
        var checks = CreateChecks(r => r.RequestUri!.AbsolutePath.EndsWith("/remotes")
            ? FakeHttpHandler.Json("""[{"api_uri":"http://audit","status":"online"}]""")
            : FakeHttpHandler.Json("""[{"id":"a1","message_id":"someone-elses","message_type":"X","status":"successful"}]"""));

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "audit-ingestion-fulltext", Context()));

        Assert.That(ex!.Message, Does.Contain("none with message id"));
    }

    [Test]
    public async Task Retry_single_retries_only_the_chosen_message_in_a_group_unique_to_the_run()
    {
        var server = new FailureServer(session, observations);
        var checks = CreateChecks(server.Handle);

        await Run(checks, "retry-single", Context());

        var failing = session.Sent.Select(s => (Message: (SmokeMessage)s.Message, Headers: s.Options.GetHeaders())).ToList();
        Assert.That(failing, Has.Count.EqualTo(2));
        Assert.That(failing.Select(f => f.Message.FailureType).Distinct().Single(), Is.EqualTo($"TestingTool.Smoke.Failure_{RunId.Replace('-', '_')}_retry_single"));
        Assert.That(failing.All(f => f.Message.Fail && f.Headers[SmokeHeaders.RunId] == RunId), Is.True);
        Assert.That(server.Retried, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Error_large_body_sends_a_body_above_the_storage_threshold_and_reads_it_whole()
    {
        var server = new FailureServer(session, observations);
        var checks = CreateChecks(server.Handle);
        var context = Context();

        await Run(checks, "error-large-body", context);

        var sent = (SmokeMessage)session.Sent.Single().Message;
        Assert.That(sent.Note.Length, Is.GreaterThanOrEqualTo(150 * 1024));
        Assert.That(JsonSerializer.SerializeToUtf8Bytes(sent).Length, Is.GreaterThan(100 * 1024).And.LessThanOrEqualTo(200 * 1024));
        Assert.That(context.Detail, Does.Contain("SHA-256"));
    }

    [Test]
    public void Error_large_body_fails_when_the_stored_body_is_cut_short_of_the_text_sent()
    {
        var server = new FailureServer(session, observations) { StoredBodyLimit = 120 * 1024 };
        var checks = CreateChecks(server.Handle);

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "error-large-body", Context()));

        Assert.That(ex!.Message, Does.Contain("cut short"));
    }

    [Test]
    public async Task Audit_large_body_sends_a_searchable_body_above_the_storage_threshold_and_reads_it_whole()
    {
        var checks = CreateChecks(AuditServer());
        var context = Context();

        await Run(checks, "audit-large-body", context);

        var sent = (SmokeMessage)session.Sent.Single().Message;
        Assert.That(sent.Fail, Is.False);
        Assert.That(sent.Note.Length, Is.GreaterThan(150 * 1024));
        Assert.That(JsonSerializer.SerializeToUtf8Bytes(sent).Length, Is.GreaterThan(100 * 1024).And.LessThanOrEqualTo(200 * 1024));
        Assert.That(context.Detail, Does.Contain("SHA-256"));
    }

    [Test]
    public void Audit_large_body_fails_when_the_stored_body_is_cut_short()
    {
        var checks = CreateChecks(AuditServer(m => JsonSerializer.Serialize(m)[..(120 * 1024)]));

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "audit-large-body", Context()));

        Assert.That(ex!.Message, Does.Contain("cut short"));
    }

    [Test]
    public void Audit_large_body_fails_when_the_stored_text_is_altered()
    {
        var checks = CreateChecks(AuditServer(m => JsonSerializer.Serialize(new SmokeMessage { RunId = m.RunId, Marker = m.Marker, Note = new string('x', m.Note.Length) })));

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "audit-large-body", Context()));

        Assert.That(ex!.Message, Does.Contain("text differs"));
    }

    [Test]
    public void Audit_large_body_ignores_search_hits_for_other_messages()
    {
        var checks = CreateChecks(r => r.RequestUri!.AbsolutePath.EndsWith("/remotes")
            ? FakeHttpHandler.Json("""[{"api_uri":"http://audit","status":"online"}]""")
            : FakeHttpHandler.Json("""[{"id":"a1","message_id":"someone-elses","message_type":"X","status":"successful","body_url":"/messages/a1/body"}]"""));

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "audit-large-body", Context()));

        Assert.That(ex!.Message, Does.Contain("none with message id"));
    }

    [Test]
    public void Audit_large_body_fails_when_the_audited_message_is_not_successful()
    {
        var checks = CreateChecks(AuditServer(status: "failed"));

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "audit-large-body", Context()));

        Assert.That(ex!.Message, Does.Contain("expected successful"));
    }

    [Test]
    public void Audit_large_body_fails_when_the_audit_instance_discarded_the_body()
    {
        var checks = CreateChecks(AuditServer(discardBody: true));

        Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "audit-large-body", Context()));
    }

    /// <summary>Serves the search hit for the message the check sent, and a body only at the body_url with its instance_id.</summary>
    Func<HttpRequestMessage, HttpResponseMessage> AuditServer(Func<SmokeMessage, string>? storedBody = null, string status = "successful", bool discardBody = false) => request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/remotes"))
        {
            return FakeHttpHandler.Json("""[{"api_uri":"http://audit","status":"online"}]""");
        }

        var sent = session.Sent.Select(s => (Id: s.Options.GetMessageId()!, Message: (SmokeMessage)s.Message)).Single();
        if (path.EndsWith("/search"))
        {
            return FakeHttpHandler.Json($$"""[{"id":"other","message_id":"someone-elses","message_type":"X","status":"successful"},{"id":"a1","message_id":"{{sent.Id}}","message_type":"X","status":"{{status}}","body_url":"/messages/a1/body?instance_id=audit-7"}]""");
        }

        if (path != "/api/messages/a1/body" || !request.RequestUri.Query.Contains("instance_id=audit-7"))
        {
            return FakeHttpHandler.Status(HttpStatusCode.NotFound);
        }

        return discardBody
            ? FakeHttpHandler.Status(HttpStatusCode.NoContent)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(storedBody?.Invoke(sent.Message) ?? JsonSerializer.Serialize(sent.Message)) };
    };

    [Test]
    public void A_stored_body_with_the_length_sent_but_other_text_fails_the_check()
    {
        var ex = Assert.Throws<SmokeCheckFailedException>(() => SmokeChecks.RequireWholeBody(200 * 1024, new string('a', 1000), new string('b', 1000), "id1"));

        Assert.That(ex!.Message, Does.Contain("text differs"));
    }

    [Test]
    public void A_stored_body_with_fewer_characters_than_sent_fails_the_check()
    {
        var ex = Assert.Throws<SmokeCheckFailedException>(() => SmokeChecks.RequireWholeBody(200 * 1024, "ab", "abc", "id1"));

        Assert.That(ex!.Message, Does.Contain("were sent"));
    }

    [Test]
    public void A_body_at_or_below_the_storage_threshold_does_not_pass()
    {
        var ex = Assert.Throws<SmokeCheckFailedException>(() => SmokeChecks.RequireWholeBody(100 * 1024, "a", "a", "id1"));

        Assert.That(ex!.Message, Does.Contain("does not exceed"));
    }

    [Test]
    public void Retry_single_fails_when_the_retry_also_resolves_the_sibling()
    {
        var server = new FailureServer(session, observations) { RetryResolvesEverything = true };
        var checks = CreateChecks(server.Handle);

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "retry-single", Context()));

        Assert.That(ex!.Message, Does.Contain("also acted on its sibling"));
    }

    [Test]
    public void Retry_group_fails_when_a_message_is_not_handled_even_though_the_api_accepted_the_retry()
    {
        var server = new FailureServer(session, observations) { HandlesRetries = false };
        var checks = CreateChecks(server.Handle);

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "retry-group", Context()));

        Assert.That(ex!.Message, Does.Contain("handled by the endpoint: False"));
    }

    [Test]
    public void Retry_wait_uses_the_retry_timeout_and_not_the_poll_timeout()
    {
        var server = new FailureServer(session, observations) { HandlesRetries = false };
        var checks = CreateChecks(server.Handle, retryTimeout: TimeSpan.FromSeconds(1));

        var ex = Assert.ThrowsAsync<SmokeCheckFailedException>(() => Run(checks, "retry-single", Context()));

        Assert.That(ex!.Message, Does.Contain("Timed out after 1s waiting for failed message"));
    }

    [Test]
    public void Retry_checks_have_room_for_setup_and_the_default_retry_wait()
    {
        var checks = new SmokeChecks(
            new SmokeApiClient(new HttpClient()),
            new SmokeMonitoringClient(new HttpClient()),
            session, observations, Options.Create(new TestingToolOptions()), new ConfigurationBuilder().Build());
        var retryChecks = checks.Create().Where(c => c.Id.StartsWith("retry-", StringComparison.Ordinal)).ToList();

        Assert.That(checks.RetryTimeout, Is.EqualTo(TimeSpan.FromMinutes(2)));
        Assert.That(retryChecks.Select(c => c.Id), Is.EquivalentTo(["retry-single", "retry-group", "retry-through-redirect"]));
        Assert.That(retryChecks.All(c => c.Timeout == TimeSpan.FromMinutes(4)), Is.True);
    }

    [Test]
    public async Task Failed_messages_left_unresolved_are_archived_when_the_check_ends()
    {
        var server = new FailureServer(session, observations);
        var checks = CreateChecks(server.Handle);

        await Run(checks, "retry-single", Context());

        Assert.That(server.Archived, Has.Count.EqualTo(1));
        Assert.That(server.Archived.Single(), Is.Not.EqualTo(server.Retried.Single()));
    }

    [Test]
    public async Task Endpoint_record_cleanup_deletes_only_the_named_run_endpoints()
    {
        var deleted = new List<string>();
        var checks = CreateChecks(r =>
        {
            if (r.Method == HttpMethod.Delete)
            {
                deleted.Add(r.RequestUri!.AbsolutePath);
                return FakeHttpHandler.Status(HttpStatusCode.NoContent);
            }

            return FakeHttpHandler.Json("""
                [{"id":"00000000-0000-0000-0000-000000000001","name":"TestingTool.Smoke.smoke-test0001.Source","monitor_heartbeat":false},
                 {"id":"00000000-0000-0000-0000-000000000002","name":"TestingTool.Smoke.smoke-test0001.Target","monitor_heartbeat":false},
                 {"id":"00000000-0000-0000-0000-000000000003","name":"TestingTool.Smoke.smoke-other.Source","monitor_heartbeat":false},
                 {"id":"00000000-0000-0000-0000-000000000004","name":"Sales","monitor_heartbeat":true}]
                """);
        });
        var context = Context();

        checks.DeleteEndpointRecords(context, $"TestingTool.Smoke.{RunId}.Source", $"TestingTool.Smoke.{RunId}.Target");
        foreach (var cleanup in context.Cleanups)
        {
            await cleanup(CancellationToken.None);
        }

        Assert.That(deleted, Is.EqualTo(["/api/endpoints/00000000-0000-0000-0000-000000000001", "/api/endpoints/00000000-0000-0000-0000-000000000002"]));
    }

    /// <summary>Answers the failed-message API calls for the messages the checks sent through the fake session.</summary>
    sealed class FailureServer(FakeMessageSession session, SmokeObservations observations)
    {
        readonly Dictionary<string, string> status = [];

        public bool RetryResolvesEverything { get; init; }
        public bool HandlesRetries { get; init; } = true;

        /// <summary>Serves the stored body cut to this many bytes, as a storage threshold bug would.</summary>
        public int? StoredBodyLimit { get; init; }
        public List<string> Retried { get; } = [];
        public List<string> Archived { get; } = [];

        IEnumerable<(string MessageId, SmokeMessage Message, string ExceptionType)> Failing => session.Sent
            .Where(s => s.Message is SmokeMessage)
            .Select(s => (s.Options.GetMessageId()!, (SmokeMessage)s.Message, ((SmokeMessage)s.Message).FailureType));

        string StatusOf(string messageId) => status.GetValueOrDefault(messageId, "unresolved");

        public HttpResponseMessage Handle(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var failing = Failing.ToList();
            if (path == "/api/recoverability/groups")
            {
                return FakeHttpHandler.Json($$"""[{"id":"g1","title":"{{failing[0].ExceptionType}}: SmokeMessageHandler.Fail()","count":{{failing.Count}}}]""");
            }

            if (path == "/api/recoverability/groups/g1/errors")
            {
                return FakeHttpHandler.Json("[" + string.Join(",", failing.Select(f => $$"""{"id":"{{f.MessageId}}","message_id":"{{f.MessageId}}","status":"{{StatusOf(f.MessageId)}}","queue_address":"TestingTool.Load"}""")) + "]");
            }

            if (path == "/api/recoverability/groups/g1/errors/retry")
            {
                failing.ForEach(f => Resolve(f.MessageId, f.Message));
                return FakeHttpHandler.Status(HttpStatusCode.Accepted);
            }

            if (path == "/api/errors/archive")
            {
                var ids = JsonSerializer.Deserialize<string[]>(request.Content!.ReadAsStringAsync().Result)!;
                Archived.AddRange(ids);
                return FakeHttpHandler.Status(HttpStatusCode.Accepted);
            }

            if (path.StartsWith("/api/messages/") && path.EndsWith("/body"))
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(failing.Single().Message);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(StoredBodyLimit is { } limit ? bytes[..limit] : bytes) };
            }

            var id = path.Split('/')[3];
            if (path.EndsWith("/retry"))
            {
                Retried.Add(id);
                failing.Where(f => RetryResolvesEverything || f.MessageId == id).ToList().ForEach(f => Resolve(f.MessageId, f.Message));
                return FakeHttpHandler.Status(HttpStatusCode.Accepted);
            }

            return FakeHttpHandler.Json($$$"""{"status":"{{{StatusOf(id)}}}","processing_attempts":[{"headers":{}}]}""");
        }

        void Resolve(string messageId, SmokeMessage message)
        {
            if (HandlesRetries)
            {
                observations.Release(message.Marker);
                SmokeMessageHandler.Process(observations, message, null, "Endpoint");
            }

            status[messageId] = "resolved";
        }
    }
}
