# Cloud database tests

The `Cloud database tests` workflow (`.github/workflows/cloud-database-tests.yml`) runs the SQL Server and PostgreSQL persistence and acceptance suites against managed databases when no image tag is supplied. Every managed target runs nightly on the default branch. Supplying an image tag selects container smoke tests instead. Starting a run cancels any run of the workflow already in progress on the same branch. The nightly run skips a commit that has already passed a nightly run, and posts to the `pulse-and-control` Slack channel when a target fails or is cancelled. For each managed target, the `.github/actions/cloud-database` action creates a server for the run, exports the connection strings below, and deletes the server when the job ends.

| Variable | Targets | Signs in with |
| --- | --- | --- |
| `ServiceControl_Persistence_SqlServer_ConnectionString` | `azure-sqlserver`, `rds-sqlserver` | The admin user name and password |
| `ServiceControl_Persistence_PostgreSql_ConnectionString` | `azure-postgresql`, `aurora-postgresql` | The admin user name and password |
| `ServiceControl_Persistence_SqlServer_TokenConnectionString` | `azure-sqlserver` | A Microsoft Entra ID token |
| `ServiceControl_Persistence_PostgreSql_TokenConnectionString` | `azure-postgresql`, `aurora-postgresql` | A Microsoft Entra ID token on Azure, an IAM token on Aurora |

## Container smoke tests

The release workflow waits for the application images and the RavenDB database image, then passes the release tag as `image-tag`. Each selected scenario runs the [container smoke tests](../tools/testing-tool/TestingTool.ContainerSmokeTests/README.md) instead of the persistence and acceptance suites. A manual run can supply any published image tag, for example `7.0.3`. The plan records the selected mode and tag. Nightly runs and manual runs without a tag run the persistence and acceptance suites, including the token authentication fixtures below.

Each smoke scenario has separate `transport`, `storage`, and `bodystorage` values, and its name joins those values with hyphens. The explicit list covers the testing tool's supported transports, persistence providers, and available body stores without testing every combination. Managed resources use same-cloud combinations where possible; repeated transports use local containers. The tool does not support Azure Storage Queues, IBM MQ, or MSMQ, so those CI transport categories are outside this smoke-test list.

| Transport | Storage | Body storage |
| --- | --- | --- |
| Azure Service Bus | Azure SQL Server | Azure Blob |
| RabbitMQ | Azure PostgreSQL | File system |
| Amazon SQS | Aurora PostgreSQL | File system |
| RabbitMQ | RDS SQL Server | File system |
| SQL Server container | SQL Server container | File system |
| PostgreSQL container | PostgreSQL container | File system |
| RabbitMQ | RavenDB container | RavenDB attachments |

Conditional installer steps provision each dependency. The SQL Server, PostgreSQL, RabbitMQ, Azure Service Bus, and Azure storage-account installers are also used by CI. The single `Run container smoke tests` step then builds the settings file and per-instance body settings from the scenario's transport, storage, and body storage, and ends with `dotnet test`. Local services expose a Docker bridge address that both the runner and the ServiceControl containers can reach. The RavenDB container uses `ghcr.io/particular/servicecontrol-ravendb` with the same tag as the application images.

File system bodies use separate primary and audit directories. Azure Blob bodies use separate containers in the account created by the Azure storage installer. RavenDB stores bodies internally and receives no external body-storage settings.

The S3 scenario is commented out because the repository has no S3 bucket installer with cleanup. It does not provide active S3 coverage. Enabling it requires bucket provisioning and cleanup, S3 settings for each instance, and inclusion in the plan's body-storage allowlist.

The Amazon SQS scenario uses the `AWS_REGION` secret and the `GHA-<run id>` queue prefix from `ci.yml`. It applies the same prefix to SNS topics for run isolation. The smoke-test step overrides its process's region; database provisioning and post-step teardown retain `AWS_DATABASE_REGION`.

The workflow delegates queue deletion to the [Amazon SQS cleanup workflow](https://github.com/Particular/NServiceBus.AmazonSQS/blob/master/.github/workflows/tests-cleanup.yml). That job must target the same AWS account and region; this repository does not verify its secrets. It does not delete SNS topics. The plan warns that the scenario leaves its prefixed topics behind.

## Schema cleanup

The cloud workflow sets `ServiceControl_TESTS_SKIP_SCHEMA_CLEANUP=true` on its test step. SQL Server and PostgreSQL test helpers leave each test's schema in place, avoiding schema-drop timeouts. Tests still use unique schemas and retain host shutdown, connection disposal, and temporary-file cleanup. The provisioning action deletes the server in its post step, including on test failure or cancellation.

When schema cleanup is disabled, SQL Server cleanup disables each completed test's full-text indexes after its host stops. This stops unfinished populations and automatic updates without dropping tables or schemas, so retained indexes do not keep indexing for later tests. Cleanup uses a separate connection because host disposal can dispose the test's data source. PostgreSQL cleanup remains a no-op.

Disabling an index still executes DDL and can encounter lock contention. This does not remove contention from concurrent schema creation or migrations, or guarantee that a live test's full-text population completes. See [ALTER FULLTEXT INDEX](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-fulltext-index-transact-sql#arguments) for the effects of `DISABLE`.

Schema cleanup remains enabled when the variable is unset or has any value other than `true` (case-insensitive). Set it only for disposable databases whose owner deletes the database after the run. Retained tables and indexes consume storage until deletion.

## Token authentication fixtures

The suites use the password connection strings. Only the token authentication fixtures use the token connection strings, and each fixture is ignored when its variable is not set. A token fixture applies the migrations to a new schema, writes a row and reads it back, all through the token login. It drops the schema through that login unless schema cleanup is disabled.

* `azure-sqlserver` makes the service principal that `azure/login` signed in as the server's Microsoft Entra admin and keeps SQL authentication enabled. The connection string has `Authentication=Active Directory Default` and no `User ID` or `Password`. SqlClient gets the token from `DefaultAzureCredential`, which finds the Azure CLI sign-in on the runner.
* `azure-postgresql` enables Microsoft Entra authentication alongside password authentication and makes the same service principal a Microsoft Entra admin of the server. The admin's role name is the principal's client ID. The connection string uses that client ID as its `Username` and sets `Token Authentication=AzureEntraId`.
* `aurora-postgresql` enables IAM database authentication on the cluster and creates an `sc_iam` user that has `rds_iam` and `CREATE` on the test database. The master user must not get `rds_iam`: a user with that role can no longer sign in with a password, and the suites sign in as the master user. The connection string sets `Token Authentication=AwsRdsIam`.

## AWS permissions

The AWS identity that the workflow uses needs `rds-db:connect` for `sc_iam`. The file `.github/actions/cloud-database/aws-iam-policy.json` lists every permission that identity needs, this one included. The workflow does not apply the file, so add a new permission to the identity by hand before the first run that depends on it.

## Running a token fixture locally

Set the fixture's variable to a connection string for a server that accepts your own token login. For example, use a server where you are the Microsoft Entra admin and have signed in with `az login`.
