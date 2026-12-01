using Particular.Aspire.Hosting.ServicePlatform.Platform;
using TestingTool.AppHost;

var options = CliOptions.Parse(args);
var storageType = options.GetValue("storage", StorageType.RavenDb);
var imageTag = options.GetValueOrDefault("tag");
var azureBlobBodyStorage = options.GetValueOrDefault("azure-blob-body-storage");
if (azureBlobBodyStorage is not null && string.IsNullOrWhiteSpace(azureBlobBodyStorage))
{
    throw new ArgumentException("--azure-blob-body-storage requires a non-blank Azure Storage connection string.");
}
var s3BodyStorage = S3BodyStorageOptions.Parse(options, azureBlobBodyStorage is not null);
Console.WriteLine($"Using storage type: {storageType}");

var builder = DistributedApplication.CreateBuilder(args);

// --- Observability stack (OTel Collector → Jaeger + Prometheus + Grafana) ---
var observability = builder.AddObservabilityStack();

// --- Particular Platform ---

var platform = builder.AddParticularPlatform("particular");
var transport = platform.AddTransport(options.GetValue("transport", TransportType.RabbitMq));

//need to add this unconditionally because the aspire plugin doens't support sql natively yet.
var raven = platform.AddPersistenceRavenDb("raven");

var primaryErrorInstance = platform
    .AddServiceControlErrorInstance("error", raven)
    .WithEnvironment("SERVICECONTROL_MAXIMUMCONCURRENCYLEVEL", "100")
    .WithEnvironment("SERVICECONTROL_ERRORINGESTIONBATCHSIZE", "25")
    .WithEnvironment("SERVICECONTROL_ERRORINGESTIONMAXPARALLELWRITERS", "4")
    .WithEnvironment("SERVICECONTROL_ERRORINGESTIONBATCHTIMEOUT", "00:00:00.100")
    .WithEnvironment("SERVICECONTROL_ALLOWMESSAGEEDITING", "true")
    .WithEnvironment("SERVICECONTROL_ENABLEEXTERNALINTEGRATIONSPUBLISHING", "true")
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", observability.Collector.GetEndpoint("otlp-grpc"))
    .WithStorageType(storageType, azureBlobBodyStorage, s3BodyStorage)
    .WithRunMode(PlatformRunMode.SetupAndRun);

for (int i = 0; i < options.GetValue("error-ingestion-scale-unit", 0); i++) {
    platform
        .AddServiceControlErrorInstance("error-scale-"  + i, raven)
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
        .WithStorageType(storageType, azureBlobBodyStorage, s3BodyStorage)
        .WithRunMode(PlatformRunMode.Run);
}

var monitoringInstance = platform.AddServiceControlMonitoringInstance("monitoring");
platform.AddServicePulse("pulse", primaryErrorInstance, monitoringInstance);

// EF persistence lives in the audit instance itself, so audit load needs a real audit container.
// The platform persistence argument stays RavenDB because the Aspire package only knows about
// platform persistences; the SQL wiring is layered on with WithStorageType.
var auditInstanceCount = options.GetValue("audit-instances", 0);

for (int i = 0; i < auditInstanceCount; i++)
{
    //note: these audit instances are currently independant and are not scale out nodes like the error ingestion ones.
    platform.AddServiceControlAuditInstance("audit" + i, primaryErrorInstance, raven)
        .WithEnvironment("SERVICECONTROL_AUDIT_INSTANCENAME", "Audit-" + i)
        .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", observability.Collector.GetEndpoint("otlp-grpc"))
        // Reports the audit ingestion and failed-import custom checks to the primary, which is the
        // only instance ServicePulse asks. Without it a failed audit import is invisible outside
        // the audit container's own log.
        .WithEnvironment("SERVICECONTROL_AUDIT_SERVICECONTROLQUEUEADDRESS", "Particular.ServiceControl")
        .WithAuditQueueName(i == 0 ? "audit" : "audit" + i)
        .WithRunMode(PlatformRunMode.SetupAndRun)
        .WithIngestionTuning()
        .WithStorageType(storageType, azureBlobBodyStorage, s3BodyStorage);
}

// --- Testing tool ---
builder.AddDotnetProject("testing-tool", "../TestingTool/TestingTool.csproj")
    .WithParticularPlatform(platform)
    .WithEnvironment("TestingTool__ServiceControlApiUrl", primaryErrorInstance.GetEndpoint("http"))
    .WithEnvironment("TestingTool__MonitoringApiUrl", monitoringInstance.GetEndpoint("http"))
    .WithEnvironment("TestingTool__AutoStartBackgroundNoise", "true")
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", observability.Collector.GetEndpoint("otlp-grpc"))
    // this should wait for the platform but cannot because error scale out leaves nodes unhealthy 
    //.WaitFor(primaryErrorInstance)
    .WaitFor(transport)
    .WaitFor(observability.Collector);

// --- Optional: override ServiceControl image tag for prerelease testing ---
builder.UseServiceControlImageTag(imageTag);

builder.Build().Run();