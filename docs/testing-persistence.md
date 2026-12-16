# Local testing of persistence providers

ServiceControl supports multiple persistence types:

* RavenDB (default)
* Microsoft SQL Server
* PostgreSQL

All persistence test projects can be run with `dotnet test` against the corresponding test project in `src/`.

## Test isolation on the SQL persisters

The SQL Server and PostgreSQL suites give each test its own **schema** in one shared database, named `sc_test_<guid>` for persistence tests and `sc_at_<guid>` for acceptance tests, and drop it on teardown by default. This uses the same `Database/Schema` setting that is offered to customers, so every run exercises that feature.

Two consequences follow:

* The connection string is used exactly as it is given, so **the database it names must already exist**. The test containers create one. An existing server that you name in the environment variable does not.
* A test failure that leaves a process behind can leave a schema behind with it. `SELECT nspname FROM pg_namespace WHERE nspname LIKE 'sc\_%'` and `SELECT name FROM sys.schemas WHERE name LIKE 'sc[_]%'` find any leftover schemas.

## RavenDB

RavenDB persistence tests start an embedded RavenDB instance for the duration of the test run.

## SQL Server

SQL Server persistence tests use [Testcontainers](https://testcontainers.com/) and expect the local image
`particular/servicecontrol-testing-sqlserver:latest`.

Build that image locally before running SQL Server persistence tests:

```shell
docker buildx build --platform=linux/amd64 --tag particular/servicecontrol-testing-sqlserver:latest ./src/Scripts/Docker/servicecontrol-testing-sqlserver
```

To use an existing SQL Server instance instead of a test container, set the `ServiceControl_Persistence_SqlServer_ConnectionString` environment variable to a valid SQL Server connection string. It must name a database that exists, not `master`, because the tests create their schemas in whatever database it points at. The test container creates a `ServiceControlTests` database for this.

## Migration tests

`ServiceControl.Migration.Tests` runs each fixture that opens a target database twice, once with SQL Server as the target and once with PostgreSQL. The PostgreSQL runs work like the PostgreSQL persistence tests: they use the server that `ServiceControl_Persistence_PostgreSql_ConnectionString` names, and start a test container when it is not set. CI sets it for the `Migration` test category.

The SQL Server runs work the same way: they use the SQL Server that `ServiceControl_Persistence_SqlServer_ConnectionString` names, and start a test container when it is not set. CI sets it for the `Migration` test category.

The server must have Full-Text Search, so run a container from the image above if your own server does not have it, and set the variable to a SQL login, for example `Server=localhost,<port>;Database=ServiceControl;User Id=sa;Password=<password>;TrustServerCertificate=True`. The database that the connection string names must already exist, because the tests create their schemas in it. The test container creates its own database.

The tests also start an embedded RavenDB server as the migration source. Run `./tools/download-ravendb-server.ps1` once before the first run, as CI does for the `Migration` test category.

## PostgreSQL

PostgreSQL persistence tests use [Testcontainers](https://testcontainers.com/) and start a `postgres:16-alpine` container automatically.

To use an existing PostgreSQL instance instead of a test container, set:

```shell
ServiceControl_Persistence_PostgreSql_ConnectionString
```

to a valid PostgreSQL connection string. It must name a database that exists, because the tests create their schemas in whatever database it points at. The test container creates a `servicecontroltests` database for this, so that test schemas do not end up in the `postgres` maintenance database.

## Timeout management persistence

The timeout store contract suite runs against the in-memory store in `ServiceControl.TimeoutManagement.Tests`, which is in the `DefaultCore` category. It runs against SQL Server in `ServiceControl.TimeoutManagement.Persistence.Tests.SqlServer` and against PostgreSQL in `ServiceControl.TimeoutManagement.Persistence.Tests.PostgreSql`, which are in the `SqlServer` and `PostgreSql` categories, so CI provides their databases on both Windows and Linux. The SQL fixtures take their connection strings from `ServiceControl_Persistence_SqlServer_ConnectionString` and `ServiceControl_Persistence_PostgreSql_ConnectionString`, as above, and start a Testcontainers container when they are not set. They use a schema named `sc_tm_<guid>` for each test, apply the real migrations to it and drop it afterwards.

## Schema cleanup

Setting `ServiceControl_TESTS_SKIP_SCHEMA_CLEANUP=true` makes the SQL Server and PostgreSQL test helpers leave each test's schema in place, avoiding schema-drop timeouts. Tests still use unique schemas and retain host shutdown, connection disposal, and temporary-file cleanup.

When schema cleanup is disabled, SQL Server cleanup disables each completed test's full-text indexes after its host stops. This stops unfinished populations and automatic updates without dropping tables or schemas, so retained indexes do not keep indexing for later tests. Cleanup uses a separate connection because host disposal can dispose the test's data source. PostgreSQL cleanup remains a no-op.

Disabling an index still executes DDL and can encounter lock contention. This does not remove contention from concurrent schema creation or migrations, or guarantee that a live test's full-text population completes. See [ALTER FULLTEXT INDEX](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-fulltext-index-transact-sql#arguments) for the effects of `DISABLE`.

Schema cleanup remains enabled when the variable is unset or has any value other than `true` (case-insensitive). Set it only for disposable databases whose owner deletes the database after the run. Retained tables and indexes consume storage until deletion.

## Token authentication fixtures

The persistence suites use the password connection strings. Only the token authentication fixtures use the token connection strings, and each fixture is ignored when its variable is not set. The [Container Smoke Tests workflow](container-smoke-tests.md) provisioner exports the token connection strings for its managed targets, but its container smoke scenarios do not run these fixtures. A token fixture applies the migrations to a new schema, writes a row and reads it back, all through the token login. It drops the schema through that login unless schema cleanup is disabled.

* `azure-sqlserver` makes the service principal that `azure/login` signed in as the server's Microsoft Entra admin and keeps SQL authentication enabled. The connection string has `Authentication=Active Directory Default` and no `User ID` or `Password`. SqlClient gets the token from `DefaultAzureCredential`, which finds the Azure CLI sign-in on the runner.
* `azure-postgresql` enables Microsoft Entra authentication alongside password authentication and makes the same service principal a Microsoft Entra admin of the server. The admin's role name is the principal's client ID. The connection string uses that client ID as its `Username` and sets `Token Authentication=AzureEntraId`.
* `aurora-postgresql` enables IAM database authentication on the cluster and creates an `sc_iam` user that has `rds_iam` and `CREATE` on the test database. The master user must not get `rds_iam`: a user with that role can no longer sign in with a password, and the suites sign in as the master user. The connection string sets `Token Authentication=AwsRdsIam`.

## Running a token fixture locally

Set the fixture's variable to a connection string for a server that accepts your own token login. For example, use a server where you are the Microsoft Entra admin and have signed in with `az login`.
