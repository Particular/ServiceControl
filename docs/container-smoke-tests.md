# Container smoke tests

The `Container Smoke Tests` workflow ([`.github/workflows/container-smoke-tests.yml`](../.github/workflows/container-smoke-tests.yml)) runs the [container smoke tests](../tools/testing-tool/TestingTool.ContainerSmokeTests/README.md) against managed and local databases. It runs every night at 03:17 UTC on the default branch using the `latest` image tag from Docker Hub. Manual and reusable calls require an `image-tag` input. The plan rejects a missing, empty, or whitespace-only tag for those calls, then trims it and checks that it is a valid container image tag. The optional `registry` input selects `docker` (Docker Hub, `docker.io/particular`, the default) or `ghcr` (`ghcr.io/particular`), and the plan rejects any other value. Starting a run cancels any run of the workflow already in progress on the same branch. Scheduled failures notify the `pulse-and-control` Slack channel; manual and release runs do not. For each managed target, the `.github/actions/cloud-database` action creates a server for the run, exports the connection strings below, and deletes the server when the job ends.

| Variable | Targets | Signs in with |
| --- | --- | --- |
| `ServiceControl_Persistence_SqlServer_ConnectionString` | `azure-sqlserver`, `rds-sqlserver` | The admin user name and password |
| `ServiceControl_Persistence_PostgreSql_ConnectionString` | `azure-postgresql`, `aurora-postgresql` | The admin user name and password |
| `ServiceControl_Persistence_SqlServer_TokenConnectionString` | `azure-sqlserver` | A Microsoft Entra ID token |
| `ServiceControl_Persistence_PostgreSql_TokenConnectionString` | `azure-postgresql`, `aurora-postgresql` | A Microsoft Entra ID token on Azure, an IAM token on Aurora |

The smoke scenarios use only the password connection strings. The token connection strings are for the [token authentication fixtures](testing-persistence.md#token-authentication-fixtures) in the persistence test projects, which this workflow does not run.

## Container smoke tests

The release workflow waits for the application images and the RavenDB database image, then passes the release tag as `image-tag` with `registry: ghcr`, because release images exist only in GHCR at that point. A manual run can supply any image tag published to the selected registry, for example `7.0.3`, and can select one scenario by name or `all`. Every run selects all scenarios, or the one scenario selected.

The scenarios are the records in [`.github/cloud-database-scenarios.json`](../.github/cloud-database-scenarios.json), the authoritative list. The plan checks out the repository, reads the file, and emits the records unchanged as the job matrix. A manual run filters them by `name`; the `target` input lists `all` and every scenario name. Each record has these fields:

- `name`: the human-readable job name and `target` input choice, unique across the file. Each `target` choice repeats a name exactly.
- `storage`: the database kind, one of `AzureSqlServer`, `AzurePostgreSQL`, `AuroraPostgreSQL`, `RdsSqlServer`, `SqlServer`, `PostgreSQL`, or `RavenDB`. The `SqlServer`, `PostgreSQL`, and `RavenDB` kinds run as containers.
- `transport`: `NetStandardAzureServiceBus`, `RabbitMQ.QuorumConventionalRouting`, `AmazonSQS`, `SqlServer`, `PostgreSQL`, or `GooglePubSub`.
- `bodyStorage`: `FileSystem`, `AzureBlob`, `S3`, or `RavenDB`.
- `MinimumVersion`: optional. The lowest ServiceControl version, as `major.minor` or `major.minor.patch`, whose images the scenario can run against. The plan reads the version from the `org.opencontainers.image.version` label of the primary image, because a tag such as `latest` does not show it, and leaves the scenario out with a notice when the image is older. A prerelease counts as its numeric version, so a `7.1.0-alpha` build meets a minimum of `7.1`. When the plan cannot read the version, it logs a warning and runs the scenario, so an image that is too old fails only that scenario's job rather than the whole run. When every selected scenario is left out, the plan fails, because a run with nothing to test would hide the cause. The Google Pub/Sub scenario sets `7.1`, because no earlier release contains the transport, and scheduled runs test the latest release.
- `CloudDatabaseTarget`: present only for managed storage. One of `azure-sqlserver`, `azure-postgresql`, `aurora-postgresql`, or `rds-sqlserver`, passed unchanged to the `cloud-database` action. The `Provision database` step runs when it is set.
- Setup flags, each either `true` or omitted. The workflow `if` conditions read them directly, so each one is precomputed from the fields above:
  - `AzureLogin`: an `Azure*` storage, the `NetStandardAzureServiceBus` transport, or `AzureBlob` bodies.
  - `AwsLogin`: `AuroraPostgreSQL` or `RdsSqlServer` storage, the `AmazonSQS` transport, or `S3` bodies. It sets the AWS credentials.
  - `GoogleCloudLogin`: the `GooglePubSub` transport. It signs in to Google Cloud and deletes the run's Pub/Sub resources afterwards.
  - `RequiresWsl`: a SQL Server or PostgreSQL container, or a RabbitMQ transport.
  - `SqlServer` and `PostgreSQL`: the container serves as storage or transport.
  - `RabbitMQ`, `AzureServiceBus`, `AzureBlob`: the matching installer runs.
  - `RavenDB`: the RavenDB container starts and is removed afterwards.
  - `S3`: the bucket is deleted afterwards.

The smoke-test step reads `storage`, `transport`, and `bodyStorage` and translates the kinds to ServiceControl's persistence and transport identifiers (`SQLServer`, `PostgreSQL`, or `RavenDB`).

The list covers the testing tool's supported transports, persistence providers, and available body stores without testing every combination. Managed resources use same-cloud combinations where possible; repeated transports use local containers. The SQL Server container uses CI's setup action with full-text search enabled. Each SQL Server and PostgreSQL container scenario uses the same container for transport and storage. The tool does not support Azure Storage Queues, IBM MQ, or MSMQ, so those CI transport categories are outside this smoke-test list.

Conditional installer steps provision each dependency. The SQL Server, PostgreSQL, RabbitMQ, Azure Service Bus, and Azure storage-account installers are also used by CI. The single `Run container smoke tests` step then builds the settings file and per-instance body settings from the scenario's transport, storage, and body storage, and ends with `dotnet test --logger GitHubActions`, which reports results as annotations and in the job summary. Local services expose a Docker bridge address that both the runner and the ServiceControl containers can reach. The plan maps the registry once, and the workflow logs in to the selected registry with the Docker Hub credentials or the `GITHUB_TOKEN`. It passes the registry path to the tests as `SC_CONTAINER_TESTS_REGISTRY`. The RavenDB container uses `servicecontrol-ravendb` from the same registry path, with the same tag as the application images. It keeps the image's default server URL, the container's private address, and allows unsecured access from private networks. An unsecured RavenDB server whose URL falls outside the allowed range, such as `0.0.0.0`, answers every request with 503.

File system bodies use separate primary and audit directories. Azure Blob bodies use separate containers in the account created by the Azure storage installer. S3 bodies use one bucket per run attempt, `sc-ct-bodies-<run id>-<attempt>`, in the `AWS_REGION` secret's region, with static credentials in the settings file and the key prefixes `error-bodies/` and `audit-bodies/`. The ServiceControl containers create the bucket when it is missing, and an `always()` step deletes it and its objects. RavenDB stores bodies internally and receives no external body-storage settings.

RavenDB Audit discards bodies above `MaxBodySizeToStore`, so the container test project excludes `audit-large-body` when the audit instance uses RavenDB storage. It reports the skipped check in the test output without counting it as passed. `error-large-body` and every other check remain enabled.

The S3 scenario needs `s3:CreateBucket`, `s3:DeleteBucket`, `s3:ListBucket`, `s3:GetObject`, `s3:PutObject`, and `s3:DeleteObject` on the AWS identity. A run killed before its cleanup step leaves its bucket behind. The nightly `clean-test-resources.yml` workflow deletes `sc-ct-bodies-` buckets older than 24 hours. Cleanup failures fail the workflow without notifying Slack.

The Amazon SQS scenario uses the `AWS_REGION` secret and the `GHA-<run id>` queue prefix from `ci.yml`. It applies the same prefix to SNS topics for run isolation. The smoke-test step overrides its process's region; database provisioning and post-step teardown retain `AWS_DATABASE_REGION`.

The workflow delegates queue deletion to the [Amazon SQS cleanup workflow](https://github.com/Particular/NServiceBus.AmazonSQS/blob/master/.github/workflows/tests-cleanup.yml). That job must target the same AWS account and region; this repository does not verify its secrets. It does not delete SNS topics. The plan warns that the scenario leaves its prefixed topics behind.

The Google Pub/Sub scenario signs in to the project in the `GOOGLE_CLOUD_PROJECT` variable through workload identity federation, with the `GCP_WORKLOAD_IDENTITY_PROVIDER` and `GCP_SERVICE_ACCOUNT` variables that CI uses. The `test` job requests `id-token: write` for this, and the `container-smoke-tests` job in `release.yml` grants it, because a called workflow gets no more token permissions than its caller. The tool reads the sign-in's credentials file through `GOOGLE_APPLICATION_CREDENTIALS`. The ServiceControl containers run as a non-root user, so the smoke-test step copies the file to a directory every user can read, mounts it read-only at `/gcp`, and sets `GOOGLE_APPLICATION_CREDENTIALS` in the settings file. The connection string sets the project and the `gha-sct-<run id>-<attempt>-` resource name prefix. The prefix isolates the attempt's topics and subscriptions, including the integration event topics that the primary's setup creates, and an `always()` step deletes every topic and subscription that carries it. A run killed before that step leaves them behind until the nightly cleanup described in [Google Cloud Pub/Sub tests](testing.md#google-cloud-pubsub) deletes them.

## Logs on failure

The test fixture prints the ServiceControl container logs when the run ends, and the start-up failure message includes them. The RavenDB container's logs print before it is removed. When any earlier step fails, the `Show infrastructure container logs` step prints the last 500 lines of every other container still on the runner, such as SQL Server, PostgreSQL, and RabbitMQ, before cleanup. It reads `docker logs` without inspecting container environment variables and ignores Docker log retrieval failures. Managed cloud databases and services have no container, so the job has no logs for them, and a container a setup action removes itself leaves none.

## AWS permissions

The file `.github/actions/cloud-database/aws-iam-policy.json` documents AWS database permissions, including `rds-db:connect` for the optional `sc_iam` token fixtures. The workflow does not apply this policy. Configure the database permissions and the [SQS transport permissions](https://docs.particular.net/transports/sqs/) on the AWS identity before running the corresponding scenario.
