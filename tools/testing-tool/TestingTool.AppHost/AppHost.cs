using Particular.Aspire.Hosting.ServicePlatform.Platform;
using TestingTool.AppHost;

var options = CliOptions.Parse(args);
var storageOptions = StorageOptions.Parse(options);
var imageTag = options.GetValueOrDefault("tag");
Console.WriteLine($"Using storage type: {storageOptions.Type}");

var builder = DistributedApplication.CreateBuilder(args);

// --- Observability stack (OTel Collector → Jaeger + Prometheus + Grafana) ---
var observability = builder.AddObservabilityStack();

// --- Particular Platform ---

var platform = builder.AddParticularPlatform("particular");
var transport = platform.AddTransport(options.GetValue("transport", TransportType.RabbitMq));
var storage = platform.AddStorage(storageOptions);

var primaryErrorInstance = platform
    .AddServiceControlErrorInstance("error", storage)
    .WithEnvironment("SERVICECONTROL_MAXIMUMCONCURRENCYLEVEL", "100")
    .WithEnvironment("SERVICECONTROL_ERRORINGESTIONBATCHSIZE", "25")
    .WithEnvironment("SERVICECONTROL_ERRORINGESTIONMAXPARALLELWRITERS", "4")
    .WithEnvironment("SERVICECONTROL_ERRORINGESTIONBATCHTIMEOUT", "00:00:00.100")
    .WithEnvironment("SERVICECONTROL_ALLOWMESSAGEEDITING", "true")
    .WithEnvironment("SERVICECONTROL_ENABLEEXTERNALINTEGRATIONSPUBLISHING", "true")
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", observability.Collector.GetEndpoint("otlp-grpc"))
    .WithBodyStorageLocation(storageOptions, "error-bodies")
    .WithRunMode(PlatformRunMode.SetupAndRun);

for (int i = 0; i < options.GetValue("error-ingestion-scale-unit", 0); i++) {
    platform
        .AddServiceControlErrorInstance("error-scale-"  + i, storage)
        .WithArgs("--error-ingestion-only")
        .WithEnvironment("SERVICECONTROL_INSTANCENAME", "Error-scale-" + i)
        .WithEnvironment("SERVICECONTROL_ENABLEEXTERNALINTEGRATIONSPUBLISHING", "true")
        .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", observability.Collector.GetEndpoint("otlp-grpc"))
        
        //scale settings
        .WithEnvironment("SERVICECONTROL_MAXIMUMCONCURRENCYLEVEL", "100")
        .WithEnvironment("SERVICECONTROL_ERRORINGESTIONBATCHSIZE", "25")
        .WithEnvironment("SERVICECONTROL_ERRORINGESTIONMAXPARALLELWRITERS", "4")
        .WithEnvironment("SERVICECONTROL_ERRORINGESTIONBATCHTIMEOUT", "00:00:00.100")
        
        //.WaitFor(primaryErrorInstance)
        .WithBodyStorageLocation(storageOptions, "error-bodies")
        .WithRunMode(PlatformRunMode.Run);
}

var monitoringInstance = platform.AddServiceControlMonitoringInstance("monitoring");
platform.AddServicePulse("pulse", primaryErrorInstance, monitoringInstance);

// EF persistence lives in the audit instance itself, so audit load needs a real audit container.
var auditInstanceCount = options.GetValue("audit-instances", 0);

for (int i = 0; i < auditInstanceCount; i++)
{
    platform.AddServiceControlAuditInstance("audit" + i, primaryErrorInstance, storage)
        .WithEnvironment("SERVICECONTROL_AUDIT_INSTANCENAME", "Audit-" + i)
        .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", observability.Collector.GetEndpoint("otlp-grpc"))
        // Reports the audit ingestion and failed-import custom checks to the primary, which is the
        // only instance ServicePulse asks. Without it a failed audit import is invisible outside
        // the audit container's own log.
        .WithEnvironment("SERVICECONTROL_AUDIT_SERVICECONTROLQUEUEADDRESS", "Particular.ServiceControl")
        .WithAuditQueueName(i == 0 ? "audit" : "audit" + i)
        .WithRunMode(PlatformRunMode.SetupAndRun)
        .WithIngestionTuning()
        // The audit instances share the sc_audit schema, and the error instance queries only the first of them,
        // so they all keep bodies where the first one does.
        .WithBodyStorageLocation(storageOptions, "audit-bodies-audit0");
}

// --- Testing tool ---
var testingTool = builder.AddDotnetProject("testing-tool", "../TestingTool/TestingTool.csproj");
testingTool
    .WithParticularPlatform(platform)
    .WithEnvironment("TestingTool__ServiceControlApiUrl", primaryErrorInstance.GetEndpoint("http"))
    .WithEnvironment("TestingTool__MonitoringApiUrl", monitoringInstance.GetEndpoint("http"))
    .WithEnvironment("TestingTool__AutoStartBackgroundNoise", "true")
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", observability.Collector.GetEndpoint("otlp-grpc"))
    // this should wait for the platform but cannot because error scale out leaves nodes unhealthy 
    //.WaitFor(primaryErrorInstance)
    .WaitFor(transport)
    .WaitFor(observability.Collector);

// The saga timeouts scenario keeps its sagas in a database of its own on the SQL Server of the platform, and needs a primary on
// SQL Server storage to report to.
if (storageOptions.Type == StorageType.SqlServer)
{
    var sqlServer = builder.CreateResourceBuilder((SqlServerServerResource)builder.Resources.Single(x => x.Name == "sqlserver"));
    var sagaTimeoutsDatabase = sqlServer.AddDatabase("saga-timeouts", "SagaTimeouts");
    testingTool.WithReference(sagaTimeoutsDatabase, "sagatimeouts").WaitFor(sagaTimeoutsDatabase);
}

// --- Optional: override ServiceControl image tag for prerelease testing ---
builder.UseServiceControlImageTag(imageTag);

builder.Build().Run();