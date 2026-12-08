# OpenTelemetry in ServiceControl serves operations teams

- Date: 2026-12-08
- Status: Proposed
- Related: [Usage report covers every customer choice](2026-10-01-usage-report-feature-coverage.md), which records the ingestion lag counts that the usage report uses.

## Context

NServiceBus endpoints export traces and metrics. The audience for this telemetry is developers. They use it to understand why their system is slow or fails.

ServiceControl has a different audience. Operations teams (DevOps, SRE, platform teams) run ServiceControl as infrastructure, next to the broker and the database. They do not need detail about how ServiceControl works internally. They need to know if the instances are healthy, and they need to know it from outside the platform. ServicePulse cannot report that ServiceControl is down or behind, because it depends on ServiceControl.

## Decision

The current OpenTelemetry support in ServiceControl is sufficient. We do not add more until we get signals from users.

### Current state

As of ServiceControl 7.0.3:

- **Metrics** are exported by the error and audit instances when an OTLP endpoint is configured.
- **Logs**, including the audit trail, can be exported over OTLP.
- **Traces** are not exported. They give more detail than operations teams need.
- **Broker and database health** are not covered. Operations teams monitor queues and databases with the tools that they already use.
- **Lag** is not shown. No metric shows that an instance is behind, or that ingestion has stopped.

| Meter | Instruments |
|---|---|
| `Particular.ServiceControl` (error instance) | `sc.error.ingestion.*`: batch, message and storage durations, `failures_total`, `consecutive_batch_failures_total` |
| | `sc.retry.*`, `sc.archive.*`: durations, message counts, operations in progress |
| | `sc.retention.*`: sweep duration, rows deleted, consecutive failures (EF Core persistence only) |
| | .NET runtime, ASP.NET Core and HttpClient instrumentation |
| `Particular.ServiceControl.Audit` (audit instance) | `sc.audit.ingestion.*`: batch and message durations, `failures_total`, `consecutive_batch_failures_total` |
| | `sc.retention.*` (EF Core persistence only) |

The Monitoring instance exports no OTel telemetry.

## Consequences

- No metric shows that an instance is behind, or that ingestion has stopped. Accepted until users ask for it. Mitigation: users can combine queue depth from the broker with the ingestion rate (the count of `sc.*.ingestion.message_duration_seconds`). SQS, RabbitMQ and Azure Service Bus export queue depth. SQL Server and PostgreSQL need an OTel Collector receiver, such as `sqlqueryreceiver`. If users ask, the cost to add lag is small: ingestion already calculates it for each message, from `ProcessingEnded` or `TimeOfFailure`, for the usage report.
- Users seldom ask for a metric that they do not know is missing. A signal can come as a support case where an instance was behind and nobody knew. Accepted. Such support cases count as a signal for this decision.
- The instrument names are not documented, and all meters are at version `0.1.0`. Accepted. A rename is a breaking change for users who alert on an instrument.
- Coverage is not equal. The audit instance has no runtime instrumentation. `sc.retention.*` exists only for EF Core persistence. The Monitoring instance exports nothing. Accepted until users ask for it.

## Alternative approaches

- **Treat ServiceControl like an endpoint, with traces and detailed metrics.** This gives the most insight into how ServiceControl works. It is rejected because operations teams do not need this detail, and every exported signal is a contract to maintain.
- **Show health only in ServicePulse.** Users would need no monitoring setup. It is rejected because ServicePulse depends on ServiceControl, so it cannot report that ServiceControl is down or behind.
- **Export ingestion lag now.** The value is already calculated, so the cost is small, and lag is the most likely request from operations teams. This is the point of leverage for a future change. It is not done now because there is no evidence yet that users monitor ServiceControl at this level.
