This page describes the internal communication methods between ServiceControl instances within a cluster.

## Event-driven interactions

The first category of communication patterns is event-driven interaction. The primary instance subscribes to events published by secondary instances using the transport's publish/subscribe mechanism.

### NewEndpointDetected

A `NewEndpointDetected` event is published when a node's Heartbeat component detects an endpoint it has not previously seen. The primary instance subscribes to this event in order to show the endpoints that have not enabled the Heartbeat plugin.

### MessageFailureResolvedByRetry

A `MessageFailureResolvedByRetry` event is published when an audit message is detected that contains ServiceControl retry headers. The primary instance subscribes to this event in order to mark the failed message record as successfully retried.

## Federated HTTP interactions

The second category of communication patterns is the federated API. The primary instance serves it at `/api` and serves its own API at `/api/instance`. The federation sends each client request to the federated instances that serve that part of the API, merges their responses, and returns one response. The code is in `src/ServiceControl.Federation`.

The federated instances are, in this order:

 * the primary instance itself, called in process rather than over HTTP
 * the instances listed in the `FederatedInstances` setting, which may include other primary instances
 * every `RemoteInstances` entry, as an audit instance

The first primary instance is the lead member. It answers requests that cannot be merged.

### Message views

Message lists, search, conversations and `messages2` reach the primary instances, for their failed messages, and the audit instances. Saga history and audit counts reach only the audit instances. Each instance answers from its own store; the federation de-duplicates and orders the rows.

The federation also sets `instance_id` on every row and on its `body_url` to `{memberKey}~{memberInstanceId}`. An empty `memberInstanceId` means the member's own store. Instances answer from their own store, so it is empty unless the member is an older primary instance that still aggregates its audit instances.

### Routed requests

A request that names an `instance_id`, such as a message body or a retry, goes to the member the key identifies. A command for a record, such as archiving a failed message, goes to the members that hold it. When no member holds it, the lead member answers.

### Connection details

`/api/connection` combines the lead member's connection details with each audit instance's details, and names an audit instance that does not answer in `errors`.

## Work outside API requests

Parts of the primary instance that need the audit instances outside an API request use the federation's member list rather than `RemoteInstances`:

 * the licensing component's audit throughput collection, which sends its requests through `IAuditInstances` and the federation's HTTP client. It reads only the owned audit instances: every `RemoteInstances` entry, and each `FederatedInstances` audit instance marked `"owned": true`. An audit instance of another federated primary is not owned, because that primary reports its throughput in its own usage report.
 * the `CheckRemotes` custom check, which reports the federated instances that the federation's health probes cannot reach
