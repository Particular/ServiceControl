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

The federation also sets `instance_id` on every row and on its `body_url` to `{memberKey}~{memberInstanceId}`. An empty `memberInstanceId` means the member's own store, which is the case for every audit instance row.

### Routed requests

A request that names an `instance_id`, such as a message body or a retry, goes to the member the key identifies. A command for a record, such as archiving a failed message, goes to the members that hold it. When no member holds it, the lead member answers.

## Remaining direct interactions

These parts of the primary instance still call the audit instances in `RemoteInstances` directly:

 * the licensing component's audit throughput collection, through `GetAuditCountsForEndpointApi` and `ConfigurationApi`
 * the `CheckRemotes` custom check, which reports audit instances that cannot be reached
 * `RemotePlatformConnectionDetailsProvider`, which adds the audit instances' connection details to `/api/instance/connection`
