# Scale-out of the primary instance is limited to error ingestion

- Date: 2026-10-09
- Status: Accepted
- Implementation: [#5801](https://github.com/Particular/ServiceControl/pull/5801) added the `--error-ingestion-only` host and the single-owner split it relies on. Link further pull requests here as they open.

## Context

The primary instance is one process that does everything the error side of the platform needs. It ingests failed messages, stages and forwards retries, archives groups, monitors heartbeats and custom checks, dispatches integration events when publishing is enabled, collects usage data, sweeps retention and serves the HTTP API that ServicePulse polls. Its default storage is an embedded RavenDB server inside the process, so a second process sharing the data was never part of the design.

SQL Server and PostgreSQL storage change that. Customers run those databases as clusters and ask whether several primaries can share the work behind a load balancer. The error ingestion path was built for concurrent writers from the start ([ingestion-pipeline.md](../ingestion-pipeline.md)), and #5801 used that to add ingestion workers that run beside one full instance. That change listed what a worker must not run: the retry pipeline, the retention sweep, integration event dispatch and heartbeat monitoring. It did not say whether the full instance itself could run more than once.

An audit on 7 October 2026 read every hosted service, message handler, controller and persister path in the primary, with every full instance configured identically and the HTTP API behind a round-robin load balancer. [primary-instance-scale-out.md](../primary-instance-scale-out.md) lists the result per component. In summary:

- Ingestion, retry claims and acknowledgements, every database-backed API read and write, ETags and authentication already tolerate several processes.
- The retry pipeline assumes one process in five places. The staging batch is selected without a claim. Every node receives from the one staging queue, and the counting-mode forwarder finishes only when its own node has received the whole batch. The forwarding pointer is a single unguarded row. Orphan adoption treats every other process as dead. Retry and archive progress, and the guards between them, live in memory. Two full instances stage every batch twice and then block each other's forwarding, so retries stop until every node restarts.
- Heartbeats are commands on the shared input queue. Each node records the share it receives in memory and runs its own check. Two full instances can report healthy endpoints as stopped and restored. They record each change in the event log, and publish it as an integration event when publishing is enabled.
- When publishing is enabled, integration event dispatch selects, publishes and then deletes rows with no claim, so an event can reach subscribers once per node.
- Throughput collection adds collected totals to the stored totals. Overlapping audit and cloud broker gathers count the same days twice. On RabbitMQ, SQL Server and PostgreSQL transports every node adds its own samples, so usage figures grow with the node count.
- The endpoints and heartbeat views, group retry and archive progress, and the manual purge status come from per-process memory.

Three constraints shape the decision:

- The bulk retry design depends on one process serialising the staging and forwarding steps ([bulk-retries-design.md](../bulk-retries-design.md)). Making that safe across processes needs a lease or a claim at every step, and a defined handover for a lease holder that dies.
- Heartbeats arrive every ten seconds per endpoint instance by default, and retry progress changes per batch. Both are kept in memory. Persisting them on every change adds write load and needs a schema the current persisters do not have.
- No test runs two full instances against one database. The concurrency tests run several writers inside one process, and the ingestion-only test asserts the hosted services of a worker.

## Decision

Exactly one full primary instance runs against a database and its queues. Horizontal scale comes from `--error-ingestion-only` workers on SQL Server and PostgreSQL.

The components that assume one full instance are listed in [primary-instance-scale-out.md](../primary-instance-scale-out.md). A change that adds a hosted service, a message handler or a controller to the primary decides whether it may run on every node. A job that may run only once checks `Settings.ErrorIngestionOnly` so that workers leave it out, and it is added to that list. `When_hosting_error_ingestion_only` fails when a worker gains a hosted service that the test does not expect.

Nothing detects a second full instance at runtime, and this decision does not add detection. The public guide [Scaling out error ingestion](https://docs.particular.net/servicecontrol/servicecontrol-instances/scaling-out-ingestion) states the constraint, and so do `Help.txt` and the topic page.

## Consequences

- Everything except ingestion is bounded by one process. Accepted. Ingestion is the path whose load grows with message volume, and the workers cover it.
- The HTTP API has one target, because workers serve only the health endpoints. Accepted.
- File system body storage must be a shared mount whenever more than one host reads or writes bodies. A startup check verifies that the path is writable, but nothing detects a path that is local to one host. Accepted. The public guide states the requirement.
- An operator who starts two full instances by mistake gets no error, only the symptoms on the topic page. The symptoms are visible: retries stop and the event log fills with heartbeat changes. A startup lease would turn the mistake into a refusal. See the alternatives.
- The per-component list ages with the code. Mitigation: the review questions on the topic page, and the ingestion-only test as the tripwire for hosted services.

## Alternative approaches

- Database leases for the jobs that may run once. A lease row or an advisory lock (`sp_getapplock`, `pg_advisory_lock`) around the retry processor and staging receiver, the retention sweep, the dispatcher, the throughput collectors and the settings sync would let several full instances run while one of them does the single-owner work. This is the main point of leverage if active-active is ever offered. It is deferred because a lease alone leaves the in-memory API state and the heartbeat split as they are, and because every lease needs renewal, expiry and a defined handover for a holder that dies, which means redesigning the retry recovery paths.
- Persist the in-memory state: a last-seen time per endpoint instance, retry and archive progress per batch, and the purge status, with the groups and endpoints API served from the database. Together with leases this is the full active-active design. It is deferred for the same reasons, and because it only pays for itself once leases exist.
- A designated owner node. A setting turns the single-owner jobs off on all but one full instance, and the others serve the API and ingest. It is rejected because heartbeats and commands still arrive on the shared input queue and are consumed by every node, so the owner's view of endpoints and retry progress stays partial. A second owner is also a configuration error that nothing detects.
- Separate queues per concern. Heartbeats, custom check reports and retry commands go to a queue that only the owner node consumes. It is rejected because it changes the platform connection contract that every endpoint and ServicePulse rely on, and it still needs an owner node.
- Sticky sessions at the load balancer. They are rejected because they make the in-memory API views consistent for one client and change nothing about the background jobs or the heartbeat split.
- Transport-level exclusivity, such as a single active consumer on RabbitMQ. It is rejected because not every supported transport offers it, and it covers the receivers but none of the timers.
