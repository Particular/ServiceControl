# Container tests

Starts the packaged ServiceControl primary, audit and monitoring containers from an image tag and runs the [testing tool](../README.md) smoke checks against them. The tool is hosted in the test process and uses the same transport as the containers.

The suite starts only the three ServiceControl containers. The services they depend on must exist already: the message broker or database that hosts the transport, the persistence database, and any cloud account and bucket. ServiceControl and the tests' endpoints create the queues, topics and tables themselves when they start. The settings that point the containers at these services are passed through untouched.

The [Container Smoke Tests workflow](../../../.github/workflows/container-smoke-tests.yml), documented in [Container smoke tests](../../../docs/container-smoke-tests.md), provisions these dependencies for its explicit scenario list. It selects transport, storage, and body storage independently, prepares settings in one script, and runs this project once per scenario, using the workflow's selected image tag and registry. The RavenDB scenario starts the published database container with the same image tag and registry. The S3 scenario uses one bucket per run attempt and deletes it afterwards; the manual S3 example below requires an existing bucket.

## Prerequisites

- A Docker daemon that the current user can reach, and access to the registry that holds the images (`docker login ghcr.io` for the default registry).
- The .NET SDK that `global.json` selects (.NET 10).
- A Particular Software license, in `PARTICULARSOFTWARE_LICENSE` for the test process and in the containers' settings file (see below).
- A transport service and a database that the host process and the containers can both reach.

## Running

The project is part of `TestingTool.slnx`, but it starts containers only when `SC_CONTAINER_TESTS_TAG` is set. While the variable is unset the container tests are skipped, so `dotnet test TestingTool.slnx` starts no container. With the variable set, the same command runs them too, so run the project explicitly:

```bash
export SC_CONTAINER_TESTS_TAG='<image tag>'
export SC_CONTAINER_TESTS_CONFIG='<path to the settings file>'
dotnet test tools/testing-tool/TestingTool.ContainerSmokeTests
```

The suite fails before starting anything when the transport is missing or is the Learning transport, because the containers cannot share its folder with the tests. The tool also runs with `TestingTool__RequireTransport=true` here, so an empty connection string is an error instead of a fallback to the Learning transport.

When the audit instance's storage is RavenDB, the run leaves out the `audit-large-body` check and prints the reason to the test output before the run starts. The audit storage comes from the merged common and audit settings, reading `SERVICECONTROL_AUDIT_STORAGETYPE` before `STORAGETYPE`, as the audit container does. The comparison ignores case; a primary-only `SERVICECONTROL_STORAGETYPE` does not affect it. Every other check, including `error-large-body`, still runs, and a check that runs and fails still fails the test. This applies only to this project: the tool's own checklist always lists every check.

Container logs are printed when the run ends, and when the containers fail to start. A credential or token problem shows in these logs even when every test passed.

## Settings

| Variable | Meaning |
| --- | --- |
| `SC_CONTAINER_TESTS_TAG` | Image tag for all three images. Required to run the container tests |
| `SC_CONTAINER_TESTS_REGISTRY` | Registry path of the images, default `ghcr.io/particular`. Use it for locally built images. The [Container Smoke Tests workflow](../../../.github/workflows/container-smoke-tests.yml) sets it from its `registry` input, which defaults to Docker Hub |
| `SC_CONTAINER_TESTS_CONFIG` | A `.env` (`KEY=VALUE`, optional `export`, optional quotes, `#` comments) or `.json` (`{"KEY":"VALUE"}`) file of environment variables for all containers |
| `SC_CONTAINER_TESTS_PRIMARY_*`, `SC_CONTAINER_TESTS_AUDIT_*`, `SC_CONTAINER_TESTS_MONITORING_*` | Environment variables for one container. The prefix is removed. They override the common settings |
| `SC_CONTAINER_TESTS_MOUNTS` | Bind mounts for all containers, `host:container[:ro\|rw]`, separated by `;` or new lines. Windows drive letters are not supported |
| `TRANSPORTTYPE`, `CONNECTIONSTRING` | The transport. Read from the process environment or the config file. The containers get them, and the tests' endpoint connects with them. The file wins over the process environment |

Set only one connection-string form: `CONNECTIONSTRING` or `SERVICECONTROL_CONNECTIONSTRING`, not both. Conflicting forms can make the tool and the containers connect to different brokers.

Precedence, last wins: the suite's defaults, the common settings, the container's own settings. The suite's defaults are `REMOTEINSTANCES` (primary to audit), `SERVICECONTROL_ALLOWMESSAGEEDITING` and `SERVICECONTROL_ENABLEEXTERNALINTEGRATIONSPUBLISHING` on the primary, which the smoke checks need.

A container receives only these settings. Other variables of the test process, such as `AWS_PROFILE`, are not forwarded, so a setting that both sides need must be set in both places. The in-process tool reads the test process's own environment.

The tool supports fewer transports than ServiceControl does. See its [Transport](../README.md#transport) section for the connection strings it accepts. ServiceControl setting names map to environment variables by replacing `/` and `.` with `_`, for example `MessageBody/S3/KeyPrefix` is `MESSAGEBODY_S3_KEYPREFIX`; see [Message body storage](../../../docs/message-body-storage.md) for the keys.

The settings file holds credentials. Keep it outside the repository or in an ignored path, and do not paste it into issues or logs. In the examples, replace each `<placeholder>` with a real value. In shell commands the placeholders are inside quotes, and in settings files quotes are optional.

## Example: PostgreSQL transport and database, file system bodies

Run PostgreSQL locally and give it a password that exists only for this test database:

```bash
POSTGRES_PASSWORD='<local-only password>'
docker run -d --name sc-test-postgres -e POSTGRES_PASSWORD="$POSTGRES_PASSWORD" -p 5432:5432 postgres
```

The tests' endpoint and the containers use the same connection string, so its host must be reachable from both. On Docker Desktop use `host.docker.internal`. On Linux use an address of the host that containers can reach, such as the gateway of Docker's bridge network (`docker network inspect bridge`), and make sure PostgreSQL accepts connections on it.

Settings file `containers.env`:

```
TRANSPORTTYPE=PostgreSQL
CONNECTIONSTRING=Host=<host address>;Port=5432;Database=postgres;Username=postgres;Password=<local-only password>
STORAGETYPE=PostgreSQL
DATABASE_CONNECTIONSTRING=Host=<host address>;Port=5432;Database=postgres;Username=postgres;Password=<local-only password>
MESSAGEBODY_STORAGETYPE=FileSystem
PARTICULARSOFTWARE_LICENSE=<license text>
```

The primary and audit instances must each have their own body location, because retention deletes whole groups under a location (see [One location per instance](../../../docs/message-body-storage.md#one-location-per-instance)). The directories are inside the containers, so mount one host directory and give each instance a subdirectory. Make both writable for the container's non-root user. Use `chmod 777` only for a scratch directory that holds test data.

With the PostgreSQL transport the in-process tool needs the queue names `Particular.ServiceControl` and `Particular.Monitoring` in quoted form, so each dotted name identifies one table rather than a schema and table. Set both with the double quotes included. These two settings change only the addresses the tool sends to. The containers keep their own queue names.

```bash
mkdir -p "$PWD/bodies/primary" "$PWD/bodies/audit"
chmod 777 "$PWD/bodies" "$PWD/bodies/primary" "$PWD/bodies/audit"
export SC_CONTAINER_TESTS_MOUNTS="$PWD/bodies:/bodies"
export SC_CONTAINER_TESTS_PRIMARY_MESSAGEBODY_FILESYSTEM_STORAGEPATH=/bodies/primary
export SC_CONTAINER_TESTS_AUDIT_MESSAGEBODY_FILESYSTEM_STORAGEPATH=/bodies/audit
export TestingTool__ServiceControlInputQueue='"Particular.ServiceControl"'
export TestingTool__MonitoringQueueName='"Particular.Monitoring"'
export SC_CONTAINER_TESTS_TAG='<image tag>'
export SC_CONTAINER_TESTS_CONFIG="$PWD/containers.env"
dotnet test tools/testing-tool/TestingTool.ContainerSmokeTests
```

## Example: Amazon SQS transport with S3 message bodies

Create these first. The suite creates no IAM roles, policies or buckets, and nothing here deletes them:

- A role, or a user, that allows SQS and SNS to create, use and tag the queues and topics under the run's name prefix, and S3 to read, write, list and delete under the run's key prefixes in the bucket. The [SQS transport documentation](https://docs.particular.net/transports/sqs/) lists the transport permissions. Grant the least that covers your prefix.
- An S3 bucket, for example `example-message-bodies`. ServiceControl setup creates the bucket when it is missing and the credentials allow it, so create it beforehand to keep that permission out of the role.

The containers read AWS configuration from files mounted read-only, and the test process reads its own copy from the host. Put a `config` and a `credentials` file in one directory, readable by the container's non-root user, for example `$PWD/aws`. The profile must resolve from those files alone, for example by assuming a role:

```
[profile smoke-test]
role_arn = arn:aws:iam::<account id>:role/<role name>
source_profile = <profile with the source credentials>
region = us-east-1
```

Use a run name that is unique per run, for example `sc-smoke-<run>`. Use a `RUN` shell variable for it in the commands below. The containers and the tests' endpoint must use the same queue prefix and the same topic prefix to communicate. The examples use one prefix for both resource types to simplify cleanup.

Settings file `containers.env`, where the AWS paths are the paths inside the container:

```
TRANSPORTTYPE=AmazonSQS
CONNECTIONSTRING=Region=us-east-1;QueueNamePrefix=sc-smoke-<run>-;TopicNamePrefix=sc-smoke-<run>-
STORAGETYPE=PostgreSQL
DATABASE_CONNECTIONSTRING=Host=<host address>;Port=5432;Database=postgres;Username=postgres;Password=<local-only password>
MESSAGEBODY_STORAGETYPE=S3
MESSAGEBODY_S3_BUCKETNAME=example-message-bodies
MESSAGEBODY_S3_REGION=us-east-1
AWS_PROFILE=smoke-test
AWS_CONFIG_FILE=/aws/config
AWS_SHARED_CREDENTIALS_FILE=/aws/credentials
PARTICULARSOFTWARE_LICENSE=<license text>
```

The primary and audit instances must not share a body key prefix, because retention deletes whole groups under a prefix. Set one per instance, scoped to the run. The environment name is the instance prefix followed by the setting name:

If you ran the PostgreSQL example in the same shell, clear its queue address overrides first. They are PostgreSQL specific and break the SQS addresses, and the file system paths do not apply to S3.

```bash
unset TestingTool__ServiceControlInputQueue TestingTool__MonitoringQueueName
unset SC_CONTAINER_TESTS_PRIMARY_MESSAGEBODY_FILESYSTEM_STORAGEPATH SC_CONTAINER_TESTS_AUDIT_MESSAGEBODY_FILESYSTEM_STORAGEPATH
RUN='<run>'
export SC_CONTAINER_TESTS_MOUNTS="$PWD/aws:/aws:ro"
export SC_CONTAINER_TESTS_PRIMARY_MESSAGEBODY_S3_KEYPREFIX="sc-smoke-$RUN/primary/"
export SC_CONTAINER_TESTS_AUDIT_MESSAGEBODY_S3_KEYPREFIX="sc-smoke-$RUN/audit/"
# The in-process tool runs on the host, so these point at the host paths.
export AWS_PROFILE=smoke-test
export AWS_CONFIG_FILE="$PWD/aws/config"
export AWS_SHARED_CREDENTIALS_FILE="$PWD/aws/credentials"
export SC_CONTAINER_TESTS_TAG='<image tag>'
export SC_CONTAINER_TESTS_CONFIG="$PWD/containers.env"
dotnet test tools/testing-tool/TestingTool.ContainerSmokeTests
```

Credentials always come from the AWS default credential chain, never from the connection string. Temporary credentials expire. A run that fails with access denied or expired token errors in the container logs or in the check details has a credential or permission problem and says nothing about the code under test. Refresh the credentials and run again with a new run name.

The `error-large-body` smoke check fails a message with a body of about 190 KiB after serialization. The transport carries it with the current check, and it is above the 100 KB external body storage threshold, so the primary stores the body under its S3 prefix. The `audit-large-body` check processes a message of the same size, so the audit instance stores that body under its own S3 prefix.

### Cleanup

The suite removes its containers and network. It does not remove anything it created in your accounts:

- SQS queues and SNS topics whose names start with the run's prefix. ServiceControl and the tests' endpoints create them when they start.
- Objects under the run's S3 key prefixes.
- The tables and schemas that ServiceControl created in the database, and the local PostgreSQL container.

Delete them by prefix after the run, with credentials that are allowed to.
