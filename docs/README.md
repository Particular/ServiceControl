# Engineering context

## About this repository

ServiceControl is the monitoring component of the Particular Service Platform: it ingests audit and error messages, tracks endpoint heartbeats, and exposes results over an HTTP API consumed by ServicePulse. For local run and debug steps, see the `README.md`. For test categories and setup, see `testing.md`. For rules a change must follow, see the Guidelines section.

- `src/` — ServiceControl, ServiceControl.Audit, ServiceControl.Monitoring instances, persisters, and their test projects
- `docs/` — design rationale, testing guidance, guidelines, and architecture decision records
- `deploy/` — PowerShell installation and management modules for ServiceControl instances
- `tools/` — build and CI helper scripts
- `.github/workflows/` — CI pipelines for build, test, container publishing, and dependency maintenance

## Start here

- [ServiceControl documentation](https://docs.particular.net/servicecontrol/) — public documentation entry point
- [README.md](../README.md) — how to run and debug ServiceControl, ServiceControl.Audit, and ServiceControl.Monitoring locally
- [Testing overview](testing.md) — index of test kinds, local setup for each, the container smoke tests workflow, and the scenario checklists to rerun after a change
- [Deployment](deployment.md) and [Packaging](packaging.md) — how instances are packaged and deployed

## Architecture and design

This section points to sources that explain why ServiceControl is designed the way it is. Each entry says which question it answers. How-to material such as testing setup stays in the pages linked under Start here.

- [Ingestion pipeline](ingestion-pipeline.md) — why batch parallelism is a storage decision, not an instance decision
- [Error ingestion design](error-ingestion-design.md) — why the relational persisters write failed messages with hand-written SQL
- [Message body storage](message-body-storage.md) — where the Audit SQL Server and PostgreSQL persisters keep message bodies, how retention removes them, and which settings are optional
- [Bulk retries design](bulk-retries-design.md) — how ServiceControl retries failed messages in bulk
- [Retries over Azure Storage Queues transport](retries-asq-transport.md) — how retries behave with one or several storage accounts
- [RavenDB-to-SQL migration design](migration/ravendb-to-sql-migration-overview.md) — why required data copies offline and persisted checkpoints drive online completion
- [Google Cloud Pub/Sub transport](google-pubsub-transport.md) — why credentials come only from Application Default Credentials, and which platform features the transport limits
- [Data versioning design](data-versioning-design.md) — which invariant keeps a cached API response from going stale
- [Event log design](eventlog-design.md) — what the event log is and what it records
- [Multiple ServiceControl instances communication](multipleservicecontrolinstancescommunication.md) — how primary, audit, and monitoring instances talk to each other
- [Handling unavailable runtime dependencies](handling-unavailable-runtime-dependencies.md) — how instances react when a dependency is unavailable
- [Telemetry](telemetry.md) — how to configure telemetry export and which metrics instances emit
- [Throughput collection](throughput-collection.md) — how usage data is collected and why the throughput queue has a fixed name
- [SQL persister schemas](sql-persister-schemas.md) — which schema each SQL persister uses by default and why a primary and an audit instance cannot share one
- [Usage report contents](usage-report.md): every key the usage report carries, every setting it leaves out, and why
- [Primary instance scale-out](primary-instance-scale-out.md): what an error ingestion worker or a timeout management host leaves out, which paths tolerate several processes, and which components assume a single full instance
- [Timeout management](timeout-management.md): where the saga timeout component ends and the error domain begins, which hosts run it, which settings it reads, and how endpoints learn its queue

## Guidelines

- [Database schema and index changes](guidelines/database-schema-and-index-changes.md) — any change to a RavenDB index definition, a document convention, or an EF Core entity or migration: treat it as a breaking change, ship it in a major release or opt-in in a minor, and record it in the upgrade guide in the same pull request.
- [Prefer Microsoft abstractions](guidelines/microsoft-abstractions.md) — changes under `src/**` except `src/ServiceControl.Config/**` that add or change a hosted service, host or builder extension, service registration, or logging: use the Microsoft abstraction, an `IHostedService` for background work, and `ILogger<T>`.
- [Prefer explicit container registration](guidelines/explicit-container-registration.md) — changes under `src/**` except `src/ServiceControl.Config/**` that add or change a service registration or constructor dependency: register services explicitly and inject through constructors.
- [Prefer explicit persistence operations](guidelines/explicit-persistence-operations.md) — changes under `src/*Persistence*/**` and any change that adds or changes a persistence operation or unit of work: use a direct data-store method that commits before it returns, and a unit of work only for caller-composed atomic batches.

## Upstream contracts

- [NServiceBus: logging](https://github.com/Particular/NServiceBus/blob/master/docs/logging.md) — when Core guarantees an `ILoggerFactory` inside an endpoint, and how components should log

## Decisions and rationale

- [Architecture and design decisions](decisions/)
- [Primary instance scale-out](decisions/2026-10-09-primary-instance-scale-out.md): why exactly one full primary instance runs against a database, and why leases and persisted state for active-active were deferred
- [RavenDB index search engine and rebuilds](decisions/2026-10-20-ravendb-index-search-engine-and-rebuilds.md) — which search engine a new or rebuilt index uses, why ServiceControl no longer writes database engine settings, how developers and operators learn about an index rebuild, why a locked index with a changed definition stops the start-up, and why ServiceControl queries only through static indexes
- [RavenDB index database placement](decisions/2026-11-12-ravendb-index-database-placement.md) — which database an index class is deployed to in the error persister, why the namespace decides it, and how to add a new index
- [Migration background copy control from ServicePulse](decisions/2026-11-18-migration-background-copy-control-from-servicepulse.md): why ServicePulse starts, pauses, resumes, retries and abandons each optional category of the RavenDB to SQL migration, why pause is a stored row state while a whole-copy cancel is a request the copier carries out, and why a windowed category takes its copies-from date at start and can move it without reading rows again
- [Usage on the Google Cloud Pub/Sub transport comes from the endpoints](decisions/2026-12-01-google-pubsub-usage-collection.md) — why the Pub/Sub transport has no broker throughput query, and why endpoint usage reports replace a Cloud Monitoring count
- [OpenTelemetry serves operations teams](decisions/2026-12-08-opentelemetry-serves-operations-teams.md) — who uses the OpenTelemetry signals of ServiceControl, which signals exist, and why no more are added until users ask, including ingestion lag

### Decisions recorded in pull requests

A pull request is listed here only when it is the canonical record for a decision area: it establishes a durable constraint or convention, or rejects an alternative likely to return, and no `docs/` file or ADR covers it. Bug fixes and routine changes are not listed; recover them from `git log` and `gh pr view`.

- Pagination limits belong to the API layer, not the persister — [#5899](https://github.com/Particular/ServiceControl/pull/5899)
- Timestamps in the error instance come from an injected `TimeProvider`, not `DateTime.UtcNow` — [#5843](https://github.com/Particular/ServiceControl/pull/5843)
- HTTPS certificates load during settings validation so an unusable certificate fails fast, and an ingestion-only worker serves its own certificate — [#5891](https://github.com/Particular/ServiceControl/pull/5891), [#5923](https://github.com/Particular/ServiceControl/pull/5923)
- Endpoint throughput recording uses an atomic upsert because duplicate keys are routine, not exceptional — [#5895](https://github.com/Particular/ServiceControl/pull/5895)
- Failed audit imports use deterministic ids derived from the message id so repeated failures do not duplicate — [#5919](https://github.com/Particular/ServiceControl/pull/5919)
- SQL Server and PostgreSQL primaries can be upgraded, but the upgrade path does not create them — [#5921](https://github.com/Particular/ServiceControl/pull/5921)
- New RavenDB databases use the Lucene search engine, and indexes still on Corax are flagged — [#5833](https://github.com/Particular/ServiceControl/pull/5833)

Keep this index current when a canonical source is added, replaced, or retired; link, do not copy.
