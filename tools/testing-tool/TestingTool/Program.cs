using System.Diagnostics.Metrics;
using TestingTool;
using TestingTool.Auditing;
using TestingTool.Contracts;
using TestingTool.Jobs;
using TestingTool.SagaTimeouts;
using TestingTool.Scenarios;
using TestingTool.Smoke;

// --- Configuration ---

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<TestingToolOptions>(builder.Configuration.GetSection("TestingTool"));

var options = builder.Configuration.GetSection("TestingTool").Get<TestingToolOptions>() ?? new TestingToolOptions();
var shardId = ShardIdResolver.Resolve();

// --- OpenTelemetry (Phase 1) ---

var meter = TelemetrySetup.CreateMeter();
builder.Services.AddTestingToolTelemetry(meter);
builder.Services.AddSingleton(meter);

// --- NServiceBus endpoint (Phase 2) ---

builder.Services.AddTestingToolEndpoint(options, builder.Configuration);

// --- Scenarios (Phase 3) ---

builder.Services.AddSingleton<IScenario>(_ => new ThirdPartyOutageScenario(shardId));
builder.Services.AddSingleton<IScenario>(_ => new TimeoutSpikeScenario(shardId));
builder.Services.AddSingleton<IScenario>(_ => new PoisonMessageScenario(shardId));
builder.Services.AddSingleton<IScenario>(_ => new DeserializationScenario(shardId));
builder.Services.AddSingleton<IScenario>(_ => new RandomBackgroundNoiseScenario(shardId));
builder.Services.AddSingleton<IScenario>(_ => new LargeMessagesScenario(shardId));
// Registered last so it is never the bypass default, which is the first scenario. The endpoint behind it starts on the first start.
builder.Services.AddSingleton<IScenario>(_ => new SagaTimeoutsScenario(shardId));
builder.Services.AddSagaTimeoutsEndpoint();

builder.Services.AddSingleton<IScenarioRegistry, ScenarioRegistry>();
builder.Services.AddSingleton<ScenarioRunner>();
builder.Services.AddSingleton<DirectErrorQueueWriter>();
builder.Services.AddSingleton(_ => new AuditMessageFactory(shardId));
builder.Services.AddSingleton<DirectAuditQueueWriter>();
builder.Services.AddSingleton(_ => new SagaTimeoutLoadMessageFactory(shardId, TimeProvider.System));
builder.Services.AddSingleton<DirectTimeoutQueueWriter>();
builder.Services.AddSingleton<TestingToolMetrics>();

// --- Recoverability/search jobs (Phase 4) ---
// The retry, archive and search jobs used to be hidden config-gated background timers. They are
// now UI-controllable jobs managed by JobRunner and exposed through /api/jobs — start/stop them
// from the web UI. Intervals/minimums still come from configuration as defaults.

builder.Services.AddHttpClient<ServiceControlClient>((sp, client) =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TestingToolOptions>>().Value;
    client.BaseAddress = new Uri(opts.ServiceControlApiUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddSingleton<JobBase, RetryJob>();
builder.Services.AddSingleton<JobBase, ArchiveJob>();
builder.Services.AddSingleton<JobBase, SearchJob>();
builder.Services.AddSingleton<JobBase, RetentionSweepJob>();
builder.Services.AddSingleton<JobBase, CustomCheckFailureJob>();
builder.Services.AddSingleton<JobRunner>();

// --- Smoke tests ---
// An API-verified checklist run from the "Smoke tests" tab. See SmokeChecks for what each check verifies.

builder.Services.AddHttpClient<SmokeApiClient>((sp, client) =>
{
    client.BaseAddress = new Uri(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TestingToolOptions>>().Value.ServiceControlApiUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient<SmokeMonitoringClient>((sp, client) =>
{
    client.BaseAddress = new Uri(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TestingToolOptions>>().Value.MonitoringApiUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton<SmokeObservations>();
builder.Services.AddSingleton<SmokeChecks>();
builder.Services.AddSingleton<IReadOnlyList<SmokeCheck>>(sp => sp.GetRequiredService<SmokeChecks>().Create());
builder.Services.AddSingleton(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TestingToolOptions>>().Value;
    var jobs = sp.GetRequiredService<JobRunner>();
    return new SmokeRunner(
        sp.GetRequiredService<IReadOnlyList<SmokeCheck>>(),
        () => jobs.All.FirstOrDefault(j => j.IsRunning && SmokeJobConflicts.Conflicts(j.Name)) is { } job
            ? $"Stop the '{job.Name}' job first. It acts on every failed message group, not only the groups of the smoke run."
            : null,
        opts.SmokeCheckTimeout,
        TimeSpan.FromSeconds(60),
        opts.SmokePollInterval,
        opts.SmokePollTimeout,
        sp.GetRequiredService<ILogger<SmokeRunner>>());
});
// Registered after the NServiceBus endpoint so it stops first and the run can still clean up through the endpoint.
builder.Services.AddHostedService<SmokeRunnerLifecycle>();

// --- Application pipeline ---

var app = builder.Build();
app.Logger.LogInformation("Using {Transport} transport", app.Services.GetRequiredService<SelectedTransport>().Name);
app.UseStaticFiles();
app.UseOpenTelemetryPrometheusScrapingEndpoint("/metrics");

var metrics = app.Services.GetRequiredService<TestingToolMetrics>();
var scClient = app.Services.GetRequiredService<ServiceControlClient>();
var jobRunner = app.Services.GetRequiredService<JobRunner>();
var startedAt = DateTimeOffset.UtcNow;
var smokeStartGate = new Lock();

// Auto-start background noise after the endpoint is ready.
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (options.AutoStartBackgroundNoise)
    {
        var runner = app.Services.GetRequiredService<ScenarioRunner>();
        runner.TryStart("background-noise", null, null, out _);
    }
});

// Graceful shutdown: stop all scenarios, jobs and bypass writer.
app.Lifetime.ApplicationStopping.Register(() =>
{
    var runner = app.Services.GetRequiredService<ScenarioRunner>();
    runner.StopAll();
    jobRunner.StopAll();
    app.Services.GetRequiredService<DirectErrorQueueWriter>().Stop();
    app.Services.GetRequiredService<DirectAuditQueueWriter>().Stop();
    app.Services.GetRequiredService<DirectTimeoutQueueWriter>().Stop();
});

// --- Health endpoints (Phase 6) ---
// Lightweight probe targets for Kubernetes liveness/readiness and docker-compose health checks.
// The chiseled runtime image has no shell/curl, so HTTP probes are used instead of exec probes.

app.MapGet("/health/live", () => Results.Ok(new { status = "alive", shardId }));

app.MapGet("/health/ready", () => Results.Ok(new { status = "ready", shardId }));

// --- API endpoints (Phase 5) ---

app.MapGet("/api/scenarios", (ScenarioRunner runner) => Results.Ok(runner.GetSnapshot()));

app.MapGet("/api/status", () => Results.Ok(new TestingToolStatus
{
    Ready = true,
    ErrorsSent = metrics.TotalErrorsSent,
    ErrorsReplayed = metrics.TotalErrorsReplayed,
    ErrorsArchived = metrics.TotalErrorsArchived,
    SearchesExecuted = metrics.TotalSearches,
    RetentionSweepsStarted = metrics.TotalRetentionSweepsStarted,
    RetentionSweepsAlreadyRunning = metrics.TotalRetentionSweepsAlreadyRunning,
    RetentionSweepsNotSupported = metrics.TotalRetentionSweepsNotSupported,
    BypassErrorsWritten = metrics.TotalBypassErrorsWritten,
    BypassErrorsFailed = metrics.TotalBypassErrorsFailed,
    AuditMessagesWritten = metrics.TotalAuditMessagesWritten,
    AuditSagaSnapshotsWritten = metrics.TotalAuditSagaSnapshotsWritten,
    AuditMessagesFailed = metrics.TotalAuditMessagesFailed,
    CustomCheckFailures = metrics.TotalCustomCheckFailures,
    ShardId = shardId,
    ActiveScenarios = metrics.ActiveScenarios,
    ActiveJobs = jobRunner.GetSnapshot().Count(j => j.Running),
    CurrentRate = Math.Round(metrics.CurrentRate, 1),
    ServiceControlUrl = scClient.BaseUrl,
    Uptime = (DateTimeOffset.UtcNow - startedAt).ToString(@"h\h\ m\m\ s\s")
}));

app.MapPost("/api/scenarios/{name}/start", async (string name, StartScenarioRequest? request, ScenarioRunner runner, CancellationToken ct) =>
{
    var duration = request?.DurationSeconds is { } secs and > 0
        ? TimeSpan.FromSeconds(secs)
        : (TimeSpan?)null;
    var interval = request?.IntervalSeconds is { } intervalSecs and > 0
        ? TimeSpan.FromSeconds(intervalSecs)
        : (TimeSpan?)null;

    if (await runner.StartAsync(name, request?.Rate, interval, duration, ct) is { } error)
        return Results.BadRequest(new { error });

    var snapshot = runner.GetSnapshot()
        .First(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    return Results.Ok(snapshot);
});

app.MapPost("/api/scenarios/{name}/stop", (string name, ScenarioRunner runner) =>
{
    if (!runner.TryStop(name))
        return Results.BadRequest(new { error = $"Scenario '{name}' is not running" });

    return Results.Ok(new { stopped = name });
});

app.MapPost("/api/scenarios/stop-all", (ScenarioRunner runner) =>
{
    runner.StopAll();
    return Results.Ok(new { stopped = "all" });
});

// --- Job endpoints (recoverability + search) ---
// These replace the hidden background timers. Jobs are started/stopped on demand from the UI.

app.MapGet("/api/jobs", () => Results.Ok(jobRunner.GetSnapshot()));

app.MapPost("/api/jobs/{name}/start", (string name, StartJobRequest? request, SmokeRunner smokeRunner) =>
{
    var interval = request?.IntervalSeconds is { } secs and > 0
        ? TimeSpan.FromSeconds(secs)
        : (TimeSpan?)null;

    // The same lock guards smoke start, so a conflicting job and a smoke run cannot both pass their check.
    lock (smokeStartGate)
    {
        if (SmokeJobConflicts.Conflicts(name) && smokeRunner.GetSnapshot().Running)
            return Results.BadRequest(new { error = $"Job '{name}' acts on every failed message group, so it cannot start while a smoke run is in progress." });

        if (!jobRunner.TryStart(name, interval, request, out var error))
            return Results.BadRequest(new { error });
    }

    var snapshot = jobRunner.GetSnapshot()
        .First(j => j.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    return Results.Ok(snapshot);
});

app.MapPost("/api/jobs/{name}/stop", (string name) =>
{
    if (!jobRunner.TryStop(name))
        return Results.BadRequest(new { error = $"Job '{name}' is not running" });

    return Results.Ok(new { stopped = name });
});

app.MapPost("/api/jobs/stop-all", () =>
{
    jobRunner.StopAll();
    return Results.Ok(new { stopped = "all" });
});

// --- Bypass endpoints (Phase 2: direct error-queue writer) ---
// These endpoints control the bypass path that writes failed-message envelopes directly to the
// ServiceControl error queue, bypassing the handler for high-throughput error load.

app.MapGet("/api/bypass/status", (DirectErrorQueueWriter writer) => Results.Ok(writer.GetStatus()));

app.MapPost("/api/bypass/start", (StartBypassRequest? request, DirectErrorQueueWriter writer, IScenarioRegistry registry) =>
{
    var scenarioName = request?.Scenario;
    if (string.IsNullOrWhiteSpace(scenarioName))
    {
        // Default to the first scenario if none specified.
        scenarioName = registry.All[0].Name;
    }

    var rate = request?.Rate ?? 100;
    var duration = request?.DurationSeconds is { } secs and > 0
        ? TimeSpan.FromSeconds(secs)
        : (TimeSpan?)null;

    if (!writer.TryStart(scenarioName, rate, duration, request?.Parallelism, out var error))
        return Results.BadRequest(new { error });

    return Results.Ok(writer.GetStatus());
});

app.MapPost("/api/bypass/stop", (DirectErrorQueueWriter writer) =>
{
    writer.Stop();
    return Results.Ok(writer.GetStatus());
});

// --- Audit bypass endpoints (direct audit-queue writer) ---
// Writes audit envelopes straight to the ServiceControl.Audit instance's audit queue, including
// whole saga episodes: the messages that drove a saga plus the snapshots they produced.

app.MapGet("/api/audit-bypass/status", (DirectAuditQueueWriter writer) => Results.Ok(writer.GetStatus()));

app.MapPost("/api/audit-bypass/start", (StartAuditBypassRequest? request, DirectAuditQueueWriter writer) =>
{
    var rate = request?.Rate ?? 100;
    var duration = request?.DurationSeconds is { } secs and > 0
        ? TimeSpan.FromSeconds(secs)
        : (TimeSpan?)null;

    if (!writer.TryStart(rate, duration, request?.Parallelism, request?.SagaSnapshotRatio, out var error))
        return Results.BadRequest(new { error });

    return Results.Ok(writer.GetStatus());
});

app.MapPost("/api/audit-bypass/stop", (DirectAuditQueueWriter writer) =>
{
    writer.Stop();
    return Results.Ok(writer.GetStatus());
});

// --- Timeout bypass endpoints (direct timeout-queue writer) ---
// Writes saga timeout protocol events straight to the timeout ingestion queue of ServiceControl.
// It runs independently of the error and audit bypass writers.

app.MapGet("/api/timeout-bypass/status", (DirectTimeoutQueueWriter writer) => Results.Ok(writer.GetStatus()));

app.MapPost("/api/timeout-bypass/start", async (StartTimeoutBypassRequest? request, DirectTimeoutQueueWriter writer, CancellationToken ct) =>
{
    var rate = request?.Rate ?? 10;
    var duration = request?.DurationSeconds is { } secs and > 0
        ? TimeSpan.FromSeconds(secs)
        : (TimeSpan?)null;

    if (await writer.TryStartAsync(rate, duration, request?.Parallelism, ct) is { } error)
        return Results.BadRequest(new { error });

    return Results.Ok(writer.GetStatus());
});

app.MapPost("/api/timeout-bypass/stop", (DirectTimeoutQueueWriter writer) =>
{
    writer.Stop();
    return Results.Ok(writer.GetStatus());
});

// --- Release-test scenario endpoints (Phase 5: release-test presets) ---
// Lists release-test presets that map to testing-tool scenarios, and allows kicking them off
// by release-test name. This satisfies the optional requirement to consider release-test
// scenarios for manual kickoff.

app.MapGet("/api/release-tests", () => Results.Ok(ReleaseTestScenarios.Presets.Select(p => new
{
    name = p.Name,
    scenario = p.ScenarioName,
    description = p.Description,
    rate = p.Rate,
    durationSeconds = p.DurationSeconds
})));

app.MapPost("/api/release-tests/{name}/start", (string name, ScenarioRunner runner) =>
{
    var preset = ReleaseTestScenarios.Find(name);
    if (preset is null)
        return Results.BadRequest(new { error = $"Unknown release-test scenario '{name}'" });

    var duration = preset.DurationSeconds is { } secs and > 0
        ? TimeSpan.FromSeconds(secs)
        : (TimeSpan?)null;

    if (!runner.TryStart(preset.ScenarioName, preset.Rate, duration, out var error))
        return Results.BadRequest(new { error });

    return Results.Ok(new { started = preset.Name, scenario = preset.ScenarioName, rate = preset.Rate });
});

// --- Smoke test endpoints ---

app.MapGet("/api/smoke", (SmokeRunner runner) => Results.Ok(runner.GetSnapshot()));

app.MapPost("/api/smoke/start", (SmokeRunner runner) =>
{
    lock (smokeStartGate)
    {
        return runner.TryStart(out var error) ? Results.Ok(runner.GetSnapshot()) : Results.BadRequest(new { error });
    }
});

app.MapPost("/api/smoke/stop", (SmokeRunner runner) =>
{
    runner.Stop();
    return Results.Ok(runner.GetSnapshot());
});

app.MapFallbackToFile("index.html");

app.Run();
// Lets WebApplicationFactory<Program> host the tool in-process.
public partial class Program;
