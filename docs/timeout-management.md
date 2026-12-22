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

`--setup` applies the timeout migrations after the primary migrations, creates the timeout queue, and then records in the timeouts schema that setup finished. In a primary a failure of either step is a warning that names the schema or queue and what to grant, and the setup of the error component still succeeds. `--setup --timeout-management-only` does only the timeout part and fails on an error.

A host that starts activates the component only when that record exists. Otherwise the component is inactive: the host creates nothing, logs a warning with the reason, advertises no `TimeoutManagementQueue`, and removes the `/api/timeouts` routes, so `GET /api/timeouts/protocol` answers 404. The same holds when `TimeoutManagement/Enabled` is `false` and when the storage cannot store timeouts, where the log message is informational. `--timeout-management-only` refuses to start instead. The record is checked once, when the host is built, so a restart is needed after setup.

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
| `Ingestion/MaxConcurrency` | 256. Messages the receiver works on at once, independent of the primary's `MaximumConcurrencyLevel`. |
| `Ingestion/BatchSize` | `Ingestion/MaxConcurrency` divided by the writers, 128 by default |
| `Ingestion/MaxParallelWriters` | 2 |
| `Ingestion/BatchTimeout`, `Ingestion/TimeToRestartAfterFailure` | 100 ms, 60 seconds |

## Connection details

`GET /api/connection` carries the string `TimeoutManagementQueue` when the component is active. Endpoints send timeout events only when it is present. The key keeps the PascalCase spelling of the other plain string key, `ErrorQueue`. A ServiceControl without the component omits it.

## Ingestion

The receiver reads the timeout queue through an ingestion pipeline, so one storage write handles a batch. A message is acknowledged when its own outcome is durable, so a failure later in a batch repeats only the rest.

The protocol header decides what happens to a message before its body is read:

| Message | Outcome |
| --- | --- |
| No `NServiceBus.SagaTimeouts.Protocol` header | Invalid. The message goes to the error queue. |
| Another protocol name, an unreadable version, or major version other than 1 | Parked. |
| Major 1, a message type this build does not know | Parked, whatever the minor version. |
| Major 1, a known type, any minor version | Processed. Fields this build does not know are ignored. |
| A known type whose body cannot be read, or a value longer than the store keeps | Invalid. |

Parked messages are stored raw with their headers, acknowledged, and bounded by `Parking/MaxBytes` and `Parking/MaxAge`. Parking a message drops the messages older than `Parking/MaxAge`. Retention drops the messages older than `Parking/MaxAge` and then the oldest messages over `Parking/MaxBytes`, keeping the newest message even when it alone exceeds the budget, so the parked bytes can exceed `Parking/MaxBytes` until the next retention sweep. When a bound drops a message, the host logs an error and the parked messages custom check reports the total dropped. The custom check fails while anything is parked, names the endpoints and the protocol versions they send, and names the version this build speaks. A parked message from an identifiable instance still updates that instance's protocol version.

Before the receiver starts, a host replays the parked messages under the `parked-replay` lease. A message that this build understands goes through the regular ingestion with its original receive time and leaves the table. The rest stays, and the replay does not touch it again until the next start. The replay reads a page of 100 messages and then applies its events and deletes its rows in one transaction. If a row is gone because retention dropped it for age or size, or because another host replayed it, the transaction applies nothing and the replay reads the page again. The lease alone could not give this guarantee, because it can expire during a long replay and a retention sweep on another host does not check it.

A parked message can be older than the terminal evidence that makes it harmless: a request that sat in the table while its timeout was canceled, triggered or completed, would create a pending timeout after replay if retention had deleted that evidence. So retention deletes a finished timeout only when its `TerminalUtc` is older than both `Retention/Terminal` and the oldest parked message, and a saga tombstone only when its creation time is older than both `Retention/SagaTombstone` and the oldest parked message. The age of a parked message is the earlier of its receive time and the send time that the sender wrote, but never older than `Parking/MaxAge` before the sweep. A message without a send time counts from its receive time. The oldest message is read after the age and size limits have dropped messages in the same sweep, so only messages that stay parked hold anything back, and newer parked messages do not hold back older rows.

The hold has limits:

- It ends at the terminal or creation time plus `Parking/MaxAge` at the latest, whatever the send times say and however many parked messages keep arriving. A message received recently that was sent a year ago holds a row for the whole `Parking/MaxAge`, and no more. The cap does not shorten a retention that is configured longer than `Parking/MaxAge`.
- It ends when the parked message leaves the table, which the age limit does `Parking/MaxAge` after it arrived.
- It covers a message that was sent before the terminal event and received after it, only while the terminal event is less than `Parking/MaxAge` old. A request that was sent earlier than that can meet a store that has forgotten the terminal evidence.
- It does not protect a timeout whose first message arrived after retention deleted the terminal evidence. Nothing recorded that evidence any more.
- The send time comes from the sender's clock and is not validated, which is why it is bounded.
- Finding the oldest message reads the whole `Parked` table once per retention batch, which is bounded by `Parking/MaxBytes`.

Every event applies only when its `(version, rank)` is greater than the stored pair. Requested and rescheduled events have rank 0, and canceled, triggered and saga completed events have rank 1. A change rejection never changes a timeout, it only adds history and settles the operation that carries its operation ID. A rejection reports version 0 when the endpoint does not know the stored version, for example for a timeout it cannot find. Version 0 is accepted on a rejection only, it takes no part in ordering, and the saga fields of a rejection may be empty. The history lists events by the time they were sent, then by version, so a rejection without a version follows the events it answers. A saga completed event ends every pending timeout of the saga and records a tombstone, so a late request or reschedule of that saga adds history but no timeout.

Events that carry the details of a timeout (due time, payload, timeout type) update them when their version is higher than the version the stored details came from, so a terminal event that arrives first does not hide the details of an earlier version. What only the request carries, the correlation value and the time of the request, is merged from the request whatever its version and whenever it arrives.

For each endpoint instance the component keeps the protocol version of the message sent last. The lowest version over the instances of an endpoint is the one commands are built for.

## Endpoints that take no control commands

Every timeout event and `EndpointStarted` may carry `controlCommands: false`, written only when false, with an empty `controlQueue`. It means the endpoint's persistence does not route control commands or the endpoint opted out. The component stores the value on the timeout, taken from the newest event that changes it, and on the endpoint instance, taken from the message sent last. A timeout is managed only when its own value and the values of all instances of the endpoint are true. A later message of an instance that carries no `controlCommands` field means true, so the next `EndpointStarted` or event from the instance enables management again. The routes answer `422` with reason `controlCommandsUnsupported` and nothing is sent to the endpoint.

## Storage

SQL Server and PostgreSQL keep the component in the `timeouts` schema, or the schema of `TimeoutManagement/Database/Schema`. The migration history table is `__TimeoutsMigrationsHistory`, so the component migrates apart from the primary. The primary schema and the timeouts schema are independent, and the connection string is the primary's unless `TimeoutManagement/Database/ConnectionString` is set. On PostgreSQL either connection string can use token authentication with the `Token Authentication` and `Token Scope` keywords, as the primary's can, and the timeout store asks for a token on every new connection.

| Table | Content |
| --- | --- |
| `ActiveTimeouts` | One row per timeout: version, rank, state, details of the latest request or reschedule, and the opaque payload. Finished rows stay until `Retention/Terminal`, because they make late events of a lower version harmless. |
| `TimeoutHistory` | Append-only, one row per timeout, version, event type and operation. |
| `Operations` | Operator requests, written before the command leaves. |
| `SagaTombstones` | One row per completed saga and endpoint. |
| `Parked` | Raw messages that need a later version. |
| `EndpointInstances` | The protocol version and the control commands flag of the message each instance sent last. |
| `Leases`, `ComponentState` | Job leases and the parked-drop counter. |

A batch is copied into a temporary table with bulk copy and applied with set-based statements in one transaction. The batch is reduced to one net change per timeout. Both databases take application locks on the batch's timeout IDs and on the `(endpoint name, saga ID)` pairs of requests, reschedules, and saga completions. A request or reschedule holds the saga lock from before its tombstone check until commit, so completion cannot miss a new timeout. Each batch takes its locks in one ascending pass: `sp_getapplock` on one of 8192 stripes on SQL Server and transaction advisory locks on the keys on PostgreSQL. Writers that share a lock run one after the other, and writers that share none can run side by side. Rows are inserted before they are updated, so a row inserted by another writer in the meantime still receives this batch's changes. A writer that still loses a race, or is a deadlock victim, repeats its batch.

### Ingestion throughput

The target is at least 40 events per second per vCPU on SQL Server and 75 on PostgreSQL, with retention keeping up. Retention running beside ingestion was not measured. The numbers below are events per second of the store, and of the whole path through the receiver, on database containers limited to 4 CPUs, on a 32 CPU docker host that other work shares, with the load generator on the same machine. They show the order of magnitude and the shape, not a guarantee.

How they were measured:

- Store only: `IngestionBenchmark` in `ServiceControl.TimeoutManagement.Persistence.Tests.SqlServer` and `ServiceControl.TimeoutManagement.Persistence.Tests.PostgreSql`, run with `dotnet test --filter Category=Benchmark` against a database. It applies about 10,500 shuffled events, so the events of one timeout land in different batches, with 10 percent duplicates, in batches of a given size by a number of parallel writers.
- Whole path: a load generator writes about 16,400 messages with the same mix into the timeout queue of the Learning transport, and the run times a primary with the settings under test until the queue is empty and the history stops growing.

| Store, batch of events by writers | SQL Server | PostgreSQL |
| --- | --- | --- |
| 5 by 1 | 84 | 382 |
| 32 by 1 | 469 | 1,985 |
| 64 by 2 | 1,212 | 6,297 |
| 128 by 1 | 1,434 | 6,560 |
| 128 by 2 | 1,953 | 7,418 |
| 128 by 4 | 1,862 | 7,380 |
| 256 by 2 | not run | 7,002 |

| Whole path on SQL Server, 4 CPUs | Messages per second | Per vCPU |
| --- | --- | --- |
| Defaults: 256 in flight, batch 128, 2 writers | 1,351 | 338 |
| 256 in flight, 1 writer, batch 256 | 1,259 | 315 |
| 256 in flight, 4 writers, batch 64 | 1,020 | 255 |
| 512 in flight, 4 writers, batch 128 | 1,362 | 341 |
| 1,024 in flight, 4 writers, batch 256 | 1,814 | 454 |
| Concurrency of 10 as the primary has it, batch 5, 2 writers | 123 | 31 |

What limits it:

- A SQL Server batch costs about 60 ms before it holds any event, whatever its size, because each of its statements compiles again against the temporary table that the batch created. So throughput follows the batch size. A batch of 5 gives 84 events per second and a batch of 128 gives 1,434, which is why the receiver has a concurrency of its own. With the primary's concurrency of 10 the batch is 5 and the target is not reached, at 31 per vCPU.
- PostgreSQL does the same work in about 12 ms, so it clears its target even with a batch of 5 and one writer (382 per second is 95 per vCPU).
- Writers wait on each other when their batches take the same application lock. Before the writers took application locks in order, four writers on SQL Server were slower than one (337 events per second at a batch of 128, with batches that took up to 19 seconds), because writers deadlocked on key-range locks and row locks, and the deadlock monitor takes seconds to pick a victim. Now two writers add about a third over one, and four add nothing on 4 CPUs, where the database is the limit.
- The endpoint instance row was written by every batch, which made every writer queue on one row at the end of its transaction. It is written now when the protocol or the control commands flag changed, or 30 seconds after its last write.

Defaults: 256 messages in flight and 2 writers, so a batch of 128. Raise `Ingestion/MaxConcurrency` for more throughput, and `Ingestion/MaxParallelWriters` only together with it, because more writers with the same messages in flight only make batches smaller.

History retention differs by database. SQL Server clusters history on the receive time and deletes `Retention/BatchSize` rows at a time from the head of the key, so deletes stay away from ingestion at the tail. PostgreSQL partitions history by receive day. Ingestion creates the partitions it needs, and retention detaches and drops a partition when its whole day is older than `Retention/History`, so the effective history retention rounds up to a day. Finished timeouts, tombstones, operations and instances are deleted in batches on both. Overdue is never stored: a pending timeout is overdue when it is due more than `OverdueGracePeriod` ago.

Retention, partition removal and parked replay claim a lease row before they run, so several hosts can share the database. The persistence tests run one set of tests against the in-memory store and both databases, see [testing persistence](testing-persistence.md).

## API

The routes and response shapes are those of the shared contracts, sections 4 and 4.1. Property names are pinned with `JsonPropertyName` in camelCase, because the primary serializes snake_case by default, and null optional properties are left out.

| Route | Permission | Notes |
| --- | --- | --- |
| `GET /api/timeouts/protocol` | `timeouts:view` | Present whenever the component is active. |
| `GET /api/timeouts` | `timeouts:view` | `status=all` and no status list the active timeouts and the finished ones that retention still keeps, but not forgotten ones. `Total-Count` header. `sort` is `dueUtc`, `-dueUtc`, `lastChangedUtc` or `-lastChangedUtc`. `perPage` is at most 200. |
| `GET /api/timeouts/{id}`, `/{id}/history`, `/groups`, `/operations/{operationId}` | `timeouts:view` | |
| `POST /api/timeouts/{id}/reschedule`, `/cancel`, `/trigger` | `timeouts:manage` | `202` with the operation ID, `409` for a version mismatch, a finished timeout or a pending operation, `422` when the endpoint protocol is unknown or too old or the endpoint takes no control commands, `503` when the receiver is down or the command could not be sent. |
| `POST /api/timeouts/{id}/forget` | `timeouts:manage` | `204` when forgotten or already forgotten at `expectedVersion`, `409` with `versionMismatch` and `storedVersion` for a stale version, `404` for an unknown timeout. Sends nothing to the endpoint. |

Forget compares `expectedVersion` and changes the state in one database update. If the update changes no row, the API reads the timeout to determine the response. It does not retry the write.

A list item is `failed` when the host's `IFailedTimeoutLookup` names its timeout ID. The primary registers no lookup, because the error stores keep message headers in a JSON column or a document and have no way to find a failed message by one header, so `failed` and `failedMessageId` stay empty. An item that `canManage` is false for carries `cannotManageReason`, a sentence for the user. The reasons are no permission, a timeout that is not pending, a pending operation, an endpoint that did not report a control queue, an endpoint whose protocol version is unknown or too old, and an endpoint that takes no control commands ("This endpoint's persistence does not support remote changes").

A request first checks the lowest protocol version of the endpoint's instances against the feature it needs, then records the operation, then dispatches the control command to the endpoint's control queue with the contract headers and the stored routing value. The command carries the version the operator confirmed, even if a newer event arrives before dispatch. A dispatch failure rejects the operation with `dispatchFailed`. Operations expire after `Retention/Operation`.

## Wire contract samples

The approved files `src/ServiceControl.TimeoutManagement.Tests/ApprovalFiles/WireContractApprovals.*.approved.txt` hold the headers and the JSON body of every message of protocol `saga-timeouts/1.0`, in both directions. Core deserializes and handles the same files in its tests, so a change to one of them is a protocol change and needs both repositories.

## Tests

`ServiceControl.TimeoutManagement.Tests` holds the unit tests, the persistence contract suite on the in-memory store, the migration approvals and the wire samples. `ServiceControl.TimeoutManagement.Persistence.Tests.SqlServer` and `ServiceControl.TimeoutManagement.Persistence.Tests.PostgreSql` run the contract suite and the database-only tests on each provider. They share their sources through `src/ServiceControl.TimeoutManagement.Persistence.Tests`. The acceptance tests under `ServiceControl.AcceptanceTests/Timeouts` run on SQL Server and PostgreSQL only, send protocol messages to the timeout queue of a primary and read them back over the API. Each acceptance test gets its own timeout schema through `Settings.TimeoutManagementCustomization`.

## Upgrading to a version with timeout management

The component is on by default, so `--setup` of an existing instance on SQL Server or PostgreSQL storage does the following when it runs against the upgraded version:

- Creates the schema `timeouts`, or the schema of `TimeoutManagement/Database/Schema`, in the database of the instance, with the tables listed under Storage and the history table `__TimeoutsMigrationsHistory`. The tables are new and no existing table changes.
- Creates the queue `<primary queue>.timeouts`, or `TimeoutManagement/Queue`, unless `--skip-queue-creation` is given. Then the queue has to exist before setup finishes.

The login of the setup needs these rights beyond the ones the instance already needs: create a schema in the database (`CREATE SCHEMA` on SQL Server, `CREATE` on the database on PostgreSQL) and create tables in it, and create queues on the transport. A login without them does not fail the setup. Setup logs a warning that names the schema or the queue, and the component stays inactive. Grant the right, or create the schema and the queue yourself and grant the login rights to create tables in the schema, and run `--setup` again. Running the setup with another login for this one step works as well.

Without a successful setup the instance starts as before. The log says that timeout management is inactive and why, and no timeout queue appears in the connection details. Endpoints that report timeouts to this instance start sending after the next restart that finds the finished setup.

To keep the component off, set `TimeoutManagement/Enabled` to `false`. Setup then creates neither the schema nor the queue. Setting it back to `true` and running `--setup` turns the component on.

This entry belongs in the public ServiceControl upgrade guide for the first release that ships the component, together with the release notes, as the database schema guideline requires.
