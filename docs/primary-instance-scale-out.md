# Primary instance scale-out

Exactly one full primary instance runs against a database and its queues. A full instance is a primary started without `--error-ingestion-only` or `--timeout-management-only`. Error ingestion scales out with `--error-ingestion-only` workers that run beside the full instance on SQL Server or PostgreSQL storage. Timeout management scales out separately with `--timeout-management-only` hosts, see below. [Scaling out error ingestion](https://docs.particular.net/servicecontrol/servicecontrol-instances/scaling-out-ingestion) is the public contract for workers. It calls the primary the Error instance. The reasoning is in [the scale-out decision](decisions/2026-10-09-primary-instance-scale-out.md).

## What a worker runs

`ErrorIngestionOnlyCommand` builds a host from the event log, external integrations, recoverability, heartbeat monitoring and custom checks components. The host has no NServiceBus endpoint and no ServiceControl API. The command sets `Settings.ErrorIngestionOnly`, and each component checks that flag to leave out the parts that may run only once:

- Recoverability runs ingestion only. The retry processor, the staging queue receiver and the retention sweep stay off.
- Heartbeat monitoring loads known endpoints into memory so that ingestion can detect new endpoints. It runs no heartbeat check and no endpoint settings sync.
- When `EnableExternalIntegrationsPublishing` is on, a worker writes integration events to the database. Only the full instance dispatches them.
- Custom checks report the worker's own ingestion health.

The command refuses RavenDB storage, for the reason given in [the ingestion pipeline page](ingestion-pipeline.md).

## What a timeout management host runs

`TimeoutManagementOnlyCommand` builds a host from the [timeout management component](timeout-management.md) alone. It has no error store, no event log, no recoverability, heartbeat monitoring or integration events, and it serves only `/api/timeouts`, the permissions route and the health endpoints. The command sets `Settings.TimeoutManagementOnly`, which makes the component start even when `TimeoutManagement/Enabled` is false. It refuses to start on storage that has no timeout persister, and before `--setup --timeout-management-only` has finished.

The timeout API for ServicePulse always lives in the primary, which advertises the timeout queue. `--timeout-management-only` hosts are workers that scale out the processing of incoming timeout events. The primary has to keep the component enabled, because `TimeoutManagement/Enabled=false` there removes the routes and the advertised queue for everyone.

Several `--timeout-management-only` hosts, and any number of primaries that host the component, can share one database and one `<primary queue>.timeouts` queue. The component keeps no state outside the database:

- Event ingestion. Hosts compete for messages on the timeout queue. A batch orders its timeouts by ID before it writes, and it applies an event only when its version and rank are greater than the stored pair, so concurrent batches converge on one state. History rows are keyed by timeout, version, event type and operation, and a repeated event adds nothing.
- Operator requests. An operation row exists before the command leaves and the outcome event updates it by operation ID, so the host that sent a command need not be the host that receives its outcome.
- Retention, partition maintenance and parked message replay. A host claims a named lease row, insert-if-absent or takeover of an expired lease, before it runs one of these jobs.
- Endpoint protocol versions. Each instance row is written only when the event was sent later than the stored one, so a late event of one host does not overwrite a newer one of another.

A deployment that runs a primary with the component and a dedicated host against the same queue splits the ingestion work between them. The component is not in the table below, because no part of it assumes a single process.

## What tolerates several processes

Workers rely on these paths, and a new component can rely on them too:

- Error ingestion. Workers compete for messages on the error queue. The batch writer guards its upserts with attempt times, tolerates a competing writer's identical row, and takes locks in a stable order (`FailedMessageBatchWriter`, `ErrorIngestionConcurrencyTests`).
- Retry claims and acknowledgements. Claims are insert-if-absent, so two batches never claim the same message. A successful retry resolves a message only when no newer attempt is stored.
- Controllers that read and write the database directly. Their ETag is a digest of the returned data with no per-process input (`DataVersion`).
- Authentication. JWT bearer tokens need no cookie, session or data protection key ring.
- Subscription, settings, custom check and known endpoint rows. Their upserts handle the insert race.
- Message bodies in Azure Blob Storage, Amazon S3 or a shared file system mount. Bodies are immutable and keyed by message id.
- Timeout management. Everything the [component](timeout-management.md) keeps is in its own schema, and its jobs take leases.

## What assumes a single full instance

Each row names a component that keeps per-process state or runs a job that a deployment must run once. The last column says what a second full instance against the same database and queues does to it. Workers leave out every component in the table except internal custom checks.

| Area | Component | With a second full instance |
| --- | --- | --- |
| Retries | Staging (`RetryProcessor`, `RetryStagingStore`) | Nothing claims a `Staging` batch, so both nodes stage the same batch and send every message to the staging queue twice. |
| Retries | Forwarding (`ReturnToSenderDequeuer`) | Both nodes receive from the one staging queue. In counting mode each forwarder waits for the whole batch, but the transport splits it between them. Retries stop until every node restarts. |
| Retries | Forwarding pointer (`RetryStagingStore`) | The pointer is one row written without a concurrency token. Two nodes that stage different batches collide on the insert or overwrite each other's pointer. |
| Retries | Orphan adoption (`RetryDocumentManager`) and recovery after a restart (`RetryProcessor`) | A starting node treats the batches of a running node as abandoned. It adopts batches the running node is still creating, and forwards the running node's batch in timeout mode. |
| Retries and archiving | Operation progress (`RetryingManager`, `OperationsManager`) | Progress lives in process memory. Group status and progress differ per node. The guards between archiving and retrying a group do not see the other node's operations. |
| Heartbeats | Heartbeat check (`EndpointInstanceMonitoring`, `HeartbeatMonitoringHostedService`) | Each node checks only the heartbeats it received from the shared input queue. A node can report a healthy endpoint as stopped and then restored. It writes an event log entry for each change, and an integration event when publishing is on. |
| Heartbeats | Endpoints API (`EndpointsMonitoringController`) | The API answers from memory loaded at startup. Endpoint lists differ per node, and `PATCH` and `DELETE` change only the serving node. |
| Heartbeats | Instance purge (`HeartbeatEndpointSettingsSyncHostedService`) | For endpoints with instance tracking off, a node deletes the known endpoint rows of instances it has no recent heartbeats from. That includes live instances whose heartbeats the other node received. |
| Integration events | Dispatch (`EventDispatcherHostedService`, `ExternalIntegrationRequestsDataStore`) | When publishing is on, dispatch selects, publishes and then deletes rows without claiming them. Overlapping drains publish the same events more than once. |
| Integration events | Subscriptions (`SubscriptionStorage`, `RavenSubscriptionStorage`) | When publishing is on, a subscribe or unsubscribe refreshes the SQL Server and PostgreSQL lookup cache only on the node that handled it, so other nodes use a stale list for up to `SubscriptionCacheDuration`. On an external RavenDB server, a node overwrites the subscriptions document with its stale copy. |
| Usage data | Throughput collectors (`AuditThroughputCollectorHostedService`, `BrokerThroughputCollectorHostedService`) | Collected totals are added to the stored totals. Overlapping audit, Azure Service Bus and Amazon SQS gathers count the same days twice. The RabbitMQ, SQL Server and PostgreSQL transport queries add the samples of every node. |
| Retention | Sweep and manual purge (`RetentionSweeper`, `RetentionApi`) | Every node sweeps. The result is correct, but the work is duplicated. Only the node that started a manual purge knows its status. |
| Custom checks | Internal checks (`InternalCustomChecksHostedService`) | Rows are keyed by host id, so every host writes its own rows, workers included. A shared condition, such as a failed error import, fails once per host. The rows of a removed host stay. |

## Changing a component

A new hosted service, message handler or controller in the primary answers two questions before it is merged:

- Does it keep state that an API answer or a guard depends on? Then the state belongs in the database, or the component is added to the table on this page.
- May a deployment run it only once? Then it checks `Settings.ErrorIngestionOnly` so that workers leave it out, and it goes in the same table.

A component that has its own host, as timeout management has, answers a third question: does it reach into the error domain? It must not. It receives what it needs through an interface that the primary implements, and the dedicated host leaves that interface at its default.

`When_hosting_error_ingestion_only` fails when a worker gains a hosted service that the test does not expect. `When_hosting_timeout_management_only` does the same for the timeout host and also fails when a service of the error domain appears in its container. The test runs with default settings, so it does not see a hosted service that only an opt-in setting registers.
