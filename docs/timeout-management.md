# Timeout management

Timeout management is a component of ServiceControl that keeps the saga timeouts which endpoints report, shows them over `/api/timeouts`, and sends operator requests back to the endpoints. The shared wire contract and the reasons for the design are in the saga timeout management proposal, which endpoints, ServiceControl and ServicePulse implement. This page describes the ServiceControl side as it is built.

## Boundary

The component is a separate set of projects that can run in the primary or in its own process:

- `ServiceControl.TimeoutManagement` holds the protocol, ingestion, API, command dispatch and jobs.
- `ServiceControl.TimeoutManagement.Persistence` holds the storage interfaces. A RavenDB implementation can be added behind them, because no interface exposes SQL, a transaction or a query language.
- `ServiceControl.TimeoutManagement.Persistence.EFCore` and its SQL Server and PostgreSQL projects implement them. They ship in the folder of the matching primary persister and the persister manifest names the type to load (`TimeoutManagementTypeName`).
- `ServiceControl.TimeoutManagement.Persistence.InMemory` is the reference implementation that the persistence tests run against.

The component does not reference the error, audit or monitoring domain. The primary adapts it: `TimeoutManagementComponent` registers the component and its connection details, and anything that needs the error store goes through an interface such as `IFailedTimeoutLookup`.

It has its own endpoint identity and queue, its own settings group, its own schema and its own migration history.

## Hosting

| Host | What runs |
| --- | --- |
| Primary | The component next to everything else, unless `TimeoutManagement/Enabled` is `false`. |
| `--timeout-management-only` | Only the component. See [primary instance scale-out](primary-instance-scale-out.md). |

The component starts only on a storage type whose persister names a `TimeoutManagementTypeName`. That is SQL Server and PostgreSQL. On other storage a primary logs why the component is inactive, advertises no timeout queue and serves no `/api/timeouts` routes, and `--timeout-management-only` refuses to start.

`--setup` creates the queue and applies the timeout migrations after the primary migrations. `--setup --timeout-management-only` does only the timeout part.

The ingestion receiver is raw transport infrastructure, as the error ingestion receiver is, and not an NServiceBus endpoint with handlers. A handler pipeline takes one message at a time, and ingestion writes batches. Command dispatch uses the dispatcher of the same infrastructure.

## Settings

Every key is under `TimeoutManagement/` in the `ServiceControl` namespace.

| Key | Default |
| --- | --- |
| `Enabled` | `true`. Ignored by the dedicated host. |
| `Queue` | `<primary queue>.timeouts` |
| `Database/ConnectionString` | The primary `Database/ConnectionString` |
| `Database/Schema` | `timeouts` |
| `Database/CommandTimeout` | 30 seconds |
| `OverdueGracePeriod` | 5 minutes |
| `PendingOperationTimeout` | 5 minutes |
| `Retention/History` | 14 days |
| `Retention/Terminal` | 7 days |
| `Retention/SagaTombstone` | 30 days |
| `Retention/Operation` | 14 days |
| `Retention/EndpointInstance` | 30 days |
| `Retention/SweepInterval` | 1 minute |
| `Retention/BatchSize` | 5000 |
| `Parking/MaxBytes` | 100 MB |
| `Parking/MaxAge` | 30 days |
| `Ingestion/BatchSize`, `Ingestion/MaxParallelWriters`, `Ingestion/BatchTimeout`, `Ingestion/TimeToRestartAfterFailure` | As for error ingestion, with a 100 ms batch timeout |

## Connection details

`GET /api/connection` carries the string `TimeoutManagementQueue` when the component is active. Endpoints send timeout events only when it is present. The key keeps the PascalCase spelling of the other plain string key, `ErrorQueue`. A ServiceControl without the component omits it.
