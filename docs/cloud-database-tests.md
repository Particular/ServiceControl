# Cloud database tests

The `Cloud database tests` workflow (`.github/workflows/cloud-database-tests.yml`) runs the [container smoke tests](../tools/testing-tool/TestingTool.ContainerSmokeTests/README.md) against managed and local databases. It runs every night at 03:17 UTC on the default branch using the `latest` image tag from Docker Hub. Manual and reusable calls require an `image-tag` input. The plan rejects a missing, empty, or whitespace-only tag for those calls, then trims it and checks that it is a valid container image tag. The optional `registry` input selects `docker` (Docker Hub, `docker.io/particular`, the default) or `ghcr` (`ghcr.io/particular`), and the plan rejects any other value. Starting a run cancels any run of the workflow already in progress on the same branch. Scheduled failures notify the `pulse-and-control` Slack channel; manual and release runs do not. For each managed target, the `.github/actions/cloud-database` action creates a server for the run, exports the connection strings below, and deletes the server when the job ends.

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

- `name`: the job name and the `target` input choice, unique across the file.
- `storage`: the database kind, one of `AzureSqlServer`, `AzurePostgreSQL`, `AuroraPostgreSQL`, `RdsSqlServer`, `LocalSqlServer`, `LocalPostgreSQL`, or `LocalRavenDB`. The `Local` kinds run as containers.
- `transport`: `NetStandardAzureServiceBus`, `RabbitMQ.QuorumConventionalRouting`, `AmazonSQS`, `LocalSqlServer`, or `LocalPostgreSQL`.
- `bodyStorage`: `FileSystem`, `AzureBlob`, `S3`, or `RavenDB`.

The workflow steps select on these values directly. The `cloud-database` action runs for the four managed storage kinds, which map to its `azure-sqlserver`, `azure-postgresql`, `aurora-postgresql`, and `rds-sqlserver` targets. The Azure login runs for an `Azure*` storage, the `NetStandardAzureServiceBus` transport, or `AzureBlob` bodies. The AWS credentials are set for `AuroraPostgreSQL` or `RdsSqlServer` storage, the `AmazonSQS` transport, or `S3` bodies. The SQL Server and PostgreSQL container installers run when either `storage` or `transport` is the matching `Local` kind. The smoke-test step translates the kinds to ServiceControl's persistence and transport identifiers (`SQLServer`, `PostgreSQL`, or `RavenDB`). The plan fails when a field is missing, a name repeats, or a `storage`, `transport`, or `bodyStorage` value is not supported.

The list covers the testing tool's supported transports, persistence providers, and available body stores without testing every combination. Managed resources use same-cloud combinations where possible; repeated transports use local containers. The local SQL Server container uses CI's setup action with full-text search enabled. Each SQL Server and PostgreSQL container scenario uses the same container for transport and storage. The tool does not support Azure Storage Queues, IBM MQ, or MSMQ, so those CI transport categories are outside this smoke-test list.

Conditional installer steps provision each dependency. The SQL Server, PostgreSQL, RabbitMQ, Azure Service Bus, and Azure storage-account installers are also used by CI. The single `Run container smoke tests` step then builds the settings file and per-instance body settings from the scenario's transport, storage, and body storage, and ends with `dotnet test --logger GitHubActions`, which reports results as annotations and in the job summary. Local services expose a Docker bridge address that both the runner and the ServiceControl containers can reach. The plan maps the registry once, and the workflow logs in to the selected registry with the Docker Hub credentials or the `GITHUB_TOKEN`. It passes the registry path to the tests as `SC_CONTAINER_TESTS_REGISTRY`. The RavenDB container uses `servicecontrol-ravendb` from the same registry path, with the same tag as the application images. It keeps the image's default server URL, the container's private address, and allows unsecured access from private networks. An unsecured RavenDB server whose URL falls outside the allowed range, such as `0.0.0.0`, answers every request with 503.

File system bodies use separate primary and audit directories. Azure Blob bodies use separate containers in the account created by the Azure storage installer. S3 bodies use one bucket per run attempt, `sc-ct-bodies-<run id>-<attempt>`, in the `AWS_REGION` secret's region, with static credentials in the settings file and the key prefixes `error-bodies/` and `audit-bodies/`. The ServiceControl containers create the bucket when it is missing, and an `always()` step deletes it and its objects. RavenDB stores bodies internally and receives no external body-storage settings.

The S3 scenario needs `s3:CreateBucket`, `s3:DeleteBucket`, `s3:ListBucket`, `s3:GetObject`, `s3:PutObject`, and `s3:DeleteObject` on the AWS identity. A run killed before its cleanup step leaves its bucket behind. The nightly `clean-s3-buckets.yml` workflow deletes `sc-ct-bodies-` buckets older than 24 hours. Cleanup failures fail the workflow without notifying Slack.

The Amazon SQS scenario uses the `AWS_REGION` secret and the `GHA-<run id>` queue prefix from `ci.yml`. It applies the same prefix to SNS topics for run isolation. The smoke-test step overrides its process's region; database provisioning and post-step teardown retain `AWS_DATABASE_REGION`.

The workflow delegates queue deletion to the [Amazon SQS cleanup workflow](https://github.com/Particular/NServiceBus.AmazonSQS/blob/master/.github/workflows/tests-cleanup.yml). That job must target the same AWS account and region; this repository does not verify its secrets. It does not delete SNS topics. The plan warns that the scenario leaves its prefixed topics behind.

## AWS permissions

The file `.github/actions/cloud-database/aws-iam-policy.json` documents AWS database permissions, including `rds-db:connect` for the optional `sc_iam` token fixtures. The workflow does not apply this policy. Configure the database permissions and the [SQS transport permissions](https://docs.particular.net/transports/sqs/) on the AWS identity before running the corresponding scenario.
