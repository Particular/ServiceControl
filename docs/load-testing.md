# Load testing

The [ServiceControl Testing Tool](../tools/testing-tool/README.md) is a .NET service that generates error load and real-world failure scenarios against a test ServiceControl instance, to validate error-ingestion performance. It has a web UI for manual control, built-in failure scenarios (third-party outage, timeout spike, poison message, and more), and OpenTelemetry telemetry.

The [testing tool README](../tools/testing-tool/README.md) is the full reference: every scenario, API endpoint, configuration setting, container usage, and scaling notes.

## Quick start: full stack with Aspire

Install the [Aspire CLI](https://aspire.dev/get-started/install-cli/) version 17 or later to build or run the AppHost.

The Aspire AppHost starts the whole system with a single command: the ServiceControl platform (RabbitMQ by default), the testing tool, and a complete observability stack (OTel Collector, Jaeger, Prometheus, and Grafana with a prebuilt dashboard).

```bash
aspire run tools/testing-tool/TestingTool.AppHost/TestingTool.AppHost.csproj
```

Aspire assigns dynamic ports. Open the web UI of the testing tool through the link in the Aspire dashboard.

The AppHost enables external integration-event publishing on the error instances, so ServiceControl writes and publishes a `MessageFailed` event for each ingested failure. This can change ingestion baselines compared with a run without it.

Useful flags, passed after `--`:

| Flag | Description |
|---|---|
| `--tag <tag>` | Test a specific ServiceControl image tag, for example a PR prerelease like `pr-1234` |
| `--storage <type>` | Storage for the error and audit instances: `RavenDb` (default), `SqlServer`, or `PostgreSql`. `SqlServer` and `PostgreSql` start no RavenDB container |
| `--error-ingestion-scale-unit <n>` | Start `n` additional error-ingestion-only ServiceControl instances |
| `--azure-blob-body-storage "<connection string>"` | Store message bodies in Azure Blob Storage instead of a volume. Applies only to `SqlServer` and `PostgreSql`. The error instance and its scale-out units share one container, and the audit instances, which share one schema, share another |
| `--s3-body-storage <bucket>` | Store message bodies in S3 instead of a volume. Applies only to `SqlServer` and `PostgreSql`, and is mutually exclusive with `--azure-blob-body-storage`. The error instance and its scale-out units share the `error-bodies/` prefix, and the audit instances, which share one schema, share the `audit-bodies-audit0/` prefix |
| `--s3-region <region>` | Region for `--s3-body-storage` |
| `--s3-service-url <url>` | S3-compatible endpoint, such as MinIO or LocalStack. It must be reachable from inside the containers, so `localhost` does not work |
| `--s3-access-key-id <key>`, `--s3-secret-access-key <secret>` | Static credentials, set both or neither. Without them, the containers use the default AWS credential chain; host credentials are not forwarded |

## Run against an existing ServiceControl

```bash
dotnet build tools/testing-tool/TestingTool.slnx --configuration Release
dotnet run --project tools/testing-tool/TestingTool --configuration Release
```

Open http://localhost:5290. The tool defaults to a ServiceControl instance at `http://localhost:33333`; to use another instance, set the `TestingTool__ServiceControlApiUrl` environment variable.

## Generating load

Everything is controllable from the web UI, or via the HTTP API:

- Scenarios: the six built-in scenarios (`third-party-outage`, `timeout-spike`, `poison-message`, `deserialization-failure`, `background-noise`, `large-messages`), each producing errors that group naturally. `large-messages` starts at 3 messages per second unless `rate` is set, sends bodies of about 256 KiB (the wire envelope is slightly larger), fails 20% of them to the error queue, and audits the rest. The bypass writer fails every message by design, so it sends the large bodies only as failures. Start with `POST /api/scenarios/{name}/start` (optional `rate` and `durationSeconds`).
- Saga timeouts: `saga-timeouts` starts a real saga every 15 seconds, each with one timeout, to give ServiceControl timeout management and ServicePulse live timeouts. It needs a SQL Server or PostgreSQL primary with timeout management enabled; see the [testing tool README](../tools/testing-tool/README.md#saga-timeouts-scenario).
- Bypass writer: high-throughput load that writes failed-message envelopes directly to the ServiceControl error queue, skipping the message handler (`POST /api/bypass/start`).
- Timeout-queue bypass: writes saga timeout protocol events directly to the timeout ingestion queue to load the timeout database, at a rate in timeout lifecycles per second with three events each (`POST /api/timeout-bypass/start`). It runs independently of the error bypass writer. See the [testing tool README](../tools/testing-tool/README.md#direct-timeout-queue-writer).
- Jobs: retry, archive, search, retention sweep, and custom-check-failure jobs exercise ServiceControl's recoverability, FTS search, and retention pipelines against the load. Jobs do not start automatically. Start them from the UI or `/api/jobs`.
- Smoke tests: the **Smoke tests** tab runs automated checks for the API behavior covered by the [testing scenarios checklist](testing-scenarios.md) against the instance under test. Do not confuse it with the load presets: it sends a few messages per check and reads the results back through the ServiceControl APIs. The [testing tool README](../tools/testing-tool/README.md#smoke-tests) lists each check, its prerequisites and its limits.
- Release-test presets: named presets mapped from the [testing scenarios](testing-scenarios.md), for example `POST /api/release-tests/ingestion-load/start`.

## Observing the run

- The Aspire dashboard shows logs and traces for every service.
- Grafana (auto-provisioned; log in with `admin`/`admin`) has a prebuilt "Testing Tool" dashboard with errors/sec by scenario, search latency p95, replay/archive rates, and errors raised versus ingested.
- Jaeger provides trace analysis and Prometheus provides metrics. The tool also exposes a Prometheus scraping endpoint at `/metrics`.
