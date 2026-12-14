# Usage on the Google Cloud Pub/Sub transport comes from the endpoints, not the broker

- Date: 2026-12-01
- Implementation: [#6088](https://github.com/Particular/ServiceControl/pull/6088), which adds the transport.
- Related: [NServiceBus #7974](https://github.com/Particular/NServiceBus/pull/7974) and [ServiceControl #5905](https://github.com/Particular/ServiceControl/pull/5905), which add endpoint usage reporting. [docs.particular.net #8607](https://github.com/Particular/docs.particular.net/pull/8607) documents it.

## Context

ServiceControl collects usage data for the licensing report from four sources. [Throughput collection](../throughput-collection.md) describes three of them: audit instances, monitoring instances, and the broker. The fourth source is the endpoints themselves.

A transport takes part in broker collection only when its customization registers an `IBrokerThroughputQuery`. The primary then runs `BrokerThroughputCollectorHostedService` once a day. That service lists the broker queues and asks for one message count per queue per UTC day. With a query registered, the report's `ReportMethod` is `Broker`, and a report can be generated only after one day of broker data in the last 30 days. Without a query, `ReportMethod` is `ServiceControl`, and a day of data from any source is enough. ServicePulse shows the "Detected broker queues" tab only for broker transports.

### Endpoint usage reporting

An endpoint on NServiceBus 10.3 or later that calls `endpointConfiguration.ReportUsageInformationToServiceControl()` reports its own usage. ServiceControl 6.22.0 and later records it. From the code in both repositories:

- The endpoint counts the `TotalProcessedSuccessfully` measurements of its incoming pipeline that carry its base queue address as the queue name tag.
- Every 10 minutes, and when the endpoint stops, it sends an `EndpointUsageReport` with the count since the last successful send to the primary's input queue. A failed send is logged, and its count carries over to the next send.
- The primary records the count under `ThroughputSource.Endpoint` for the UTC day of the report's timestamp. `ThroughputDataExtensions.DailyThroughput` prefers endpoint data over audit, monitoring and broker data for the same day.

### What Pub/Sub offers

The Pub/Sub API returns no message counts. Counts come from Cloud Monitoring, a separate Google Cloud service ([Pub/Sub monitoring](https://docs.cloud.google.com/pubsub/docs/monitoring), [metrics list](https://docs.cloud.google.com/monitoring/api/metrics_gcp_p_z)):

- `pubsub.googleapis.com/subscription/ack_message_count` counts acknowledged messages per subscription. Google samples it every 60 seconds, a data point can take up to 181 seconds to become visible, and the docs warn of "occasional gaps in the data."
- No document says the count is deduplicated. Pub/Sub can redeliver a message after a successful acknowledgment, and "dead-lettered messages may show up as pull acks."
- Cloud Monitoring keeps Pub/Sub metrics for [6 weeks](https://docs.cloud.google.com/monitoring/quotas#data_retention_policy).
- Reading metrics requires `monitoring.timeSeries.list`, which `roles/monitoring.viewer` grants at project level. Google charges [$0.50 per million time series returned](https://cloud.google.com/stackdriver/pricing) above a free million each month.
- The [Pub/Sub emulator](https://docs.cloud.google.com/pubsub/docs/emulator) emulates only the Pub/Sub API, so emulator traffic has no metrics. This is inferred from the emulator documentation, which does not mention Cloud Monitoring.

### How the transport lays out an endpoint

The transport's [topology](https://github.com/Particular/NServiceBus.Transport.GooglePubSub/blob/master/docs/topology.md) differs from that of every transport with a broker query:

- A queue is a topic and a subscription with the same ID.
- Events do not reach the endpoint's queue. Each event type has its own topic, and each subscribing endpoint has its own subscription on it, with the ID `{receive address}-{topic ID}`. Above 255 characters, the ID becomes `sub-` followed by 16 hexadecimal characters of a SHA-256 hash, which does not reveal the endpoint.
- Unsubscribing deletes the event subscription.

On Azure Service Bus, SQS and RabbitMQ, events are forwarded into the endpoint's input queue, so one queue count covers everything an endpoint processes. On Pub/Sub, an endpoint that handles commands and *N* event types receives from *N* + 1 subscriptions. A broker count per endpoint therefore depends on mapping subscription IDs back to receive addresses.

### Constraints

- Every source must report the same name for an endpoint, because the report groups sources by sanitized name. Otherwise the report lists the endpoint twice.
- ServicePulse and Particular's internal report analysis read `MessageTransport` and `ReportMethod`, and `DailyThroughput` must stay in sync with the internal tools. A new value affects components outside this repository.

## Decision

The Pub/Sub transport customization registers no `IBrokerThroughputQuery`. Usage on Pub/Sub comes from the sources available on every transport without a broker query: audit instances, monitoring instances, and endpoint usage reports. Customers can use any combination of them. The report carries `ReportMethod` = `ServiceControl` and `MessageTransport` = `GooglePubSub`.

The Pub/Sub documentation recommends calling `ReportUsageInformationToServiceControl()` on every endpoint, because it is the one source that needs no audit or monitoring instance. The transport package requires NServiceBus 10.3 as its minimum version, so every Pub/Sub endpoint can call it.

Endpoint reports avoid the problems of a broker count on this transport. The count belongs to the endpoint, and the receiver pulls event subscriptions into the same pipeline, so events are counted with commands under the endpoint's name. The count needs no Cloud Monitoring access, no IAM role beyond sending to the primary, and no knowledge of how the transport names subscriptions. It works with the emulator, and `DailyThroughput` already ranks it above every other source.

## Consequences

- Usage reporting is opt-in per endpoint. An endpoint that neither reports usage nor sends audit or monitoring data is missing from the report, and nothing on the broker side detects the gap. Accepted. The documentation names the call, and audit or monitoring data covers endpoints that already use them. If reports from the field show endpoints missing, a broker query as described under [Broker query that sums an endpoint's subscriptions](#broker-query-that-sums-an-endpoints-subscriptions) can be added later, and endpoint data keeps precedence over it.
- The transport package references NServiceBus 10.2.10 and must move to 10.3 before `ReportUsageInformationToServiceControl()` can be documented, which is in prerelease (`10.3.0-alpha.3`). Accepted, because the transport is not released yet and usage can be collected through audit or monitoring instances until the transport moves to 10.3.
- Only successfully processed messages count. Messages that an endpoint moves to the error queue are not counted. Accepted.
- An endpoint holds its count in memory. A process that ends without stopping the endpoint loses up to 10 minutes of counts. Accepted.
- A report can be generated from a single error instance once endpoints report, without an audit or monitoring instance.
- ServicePulse treats every transport it does not list as non-broker as a broker transport (`isBrokerTransport` in ServicePulse's `src/Frontend/src/stores/ThroughputStore.ts`). With `GooglePubSub`, ServicePulse expects a broker connection, and ServiceControl reports none. The usage pages therefore show a connection error that cannot be fixed, an unnamed transport, and an empty "Detected broker queues" tab. IBM MQ has the same behavior. ServicePulse must list `GooglePubSub` as a transport without broker collection before the transport is released. Its instructions for such transports mention only audit and monitoring data and must also name `ReportUsageInformationToServiceControl()`.
- With that change, ServicePulse shows no "Detected broker queues" tab for Pub/Sub. Subscriptions consumed by applications that are not NServiceBus endpoints do not count toward licensing, so the report loses nothing it needs.
- The report contract in `Particular.LicensingComponent.Report` treats `MessageTransport` and `ReportMethod` as free text and validates only the signature, so it accepts `GooglePubSub` without a new package version.
- Particular's internal report validator was checked and accepts the report without changes. It branches on `ReportMethod`, and on `MessageTransport` only to normalize SQL Server and PostgreSQL queue names. It prefers endpoint data over audit, monitoring and broker data for the same day, the same precedence as `DailyThroughput`. One internal system that stores `MessageTransport` defines its allowed values outside the validator's code, and that was not checked.
- [`docs/google-pubsub-transport.md`](../google-pubsub-transport.md#usage-reporting) describes usage reporting on this transport. The public [usage reporting setup](https://docs.particular.net/servicepulse/usage-reporting-setup) page needs a Pub/Sub section that names the endpoint call.

## Alternative approaches

### Broker query per subscription

`GooglePubSubQuery : BrokerThroughputQuery` lists subscriptions and reads the daily sum of `ack_message_count` for each one, excluding `delivery_type="filter"`. Each subscription becomes one broker queue.

This counts every subscription whatever the endpoint configuration. Each event subscription appears as a separate queue, for example `Sales-events.Shipping.OrderShipped`, which does not match the `Sales` endpoint known from other sources. Users must mark each one in ServicePulse, the report splits an endpoint's events from its commands, and hashed `sub-…` IDs cannot be identified. The problem grows with the number of event types. Rejected.

### Broker query that sums an endpoint's subscriptions

The query works like the previous one, but attributes each subscription to an input queue before it reports:

1. List subscriptions in the project. Each subscription carries its topic.
2. A subscription whose ID equals its topic ID is an input queue.
3. A subscription with an ID of `{queue}-{topic ID}` belongs to `{queue}` when `{queue}` is an input queue.
4. A `sub-…` subscription belongs to the input queue whose `SHA-256("{queue}-{topic ID}")` matches.
5. Sum the daily `ack_message_count` of each input queue's subscriptions.

This counts every endpoint whatever its configuration, at the granularity the other brokers report. It was the strongest alternative. Its costs:

- Steps 3 and 4 depend on how the transport derives an event subscription ID. The transport would have to document that derivation as a public contract, or expose a method that returns the subscription ID for a receive address and topic ID.
- `SanitizeEndpointName` must prepend `ResourceNamePrefix`, or every endpoint appears twice when a prefix is set.
- The error instance's own identity needs `roles/monitoring.viewer`. ServiceControl takes Pub/Sub credentials only from Application Default Credentials ([Google Cloud Pub/Sub transport](../google-pubsub-transport.md#credentials)), so the query cannot take a separate metrics credential the way the Azure Service Bus and SQS queries do.
- The query cannot work with the emulator.
- The 6-week retention limits the initial backfill to about 42 days. Gaps that fill in after collection are lost, because the collector never revisits a day. Redelivered messages may be counted twice.
- A subscription deleted by `Unsubscribe` is no longer listed, so up to a day of its history is lost.

Rejected, because endpoint reports count the same messages under the endpoint's name without these costs, apart from the opt-in. This is the alternative to revisit if opt-in proves insufficient. Endpoint data would keep precedence over it.

### Subscription labels

The transport would label each subscription it creates with its receive address, and the previous query would read the label instead of parsing the ID.

Label values are limited to 63 lowercase characters, so a label cannot hold an arbitrary receive address and would need a hash anyway. Cloud Monitoring does not put subscription labels on time series, so the query would still list subscriptions. Subscriptions created by deployment tools would lack the label. Rejected.
