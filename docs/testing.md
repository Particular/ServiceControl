# Testing

ServiceControl tests cover different components and behaviors.

## Unit tests

ServiceControl components have specific unit test projects verifying their behaviors and API.

## Packaging tests

Packaging tests check:

- Folder structure and content of the [packaging process](packaging.md) output.
- That packaged [assembly versions match](packaging.md#assembly-mismatches).

## Installation engine tests

Installation engine tests run partial installations and check:

- That the generated configuration is correct.
- That transport and persistence are correctly extracted.

On Windows, [PackagedRavenDBTests](../src/ServiceControlInstaller.Engine.UnitTests/Validation/PackagedRavenDBTests.cs) starts the server extracted from the installer's embedded `RavenDBServer.zip`. It verifies the native Kafka dependencies are absent and checks document persistence and indexing before and after a restart. These tests run in the `Windows-DefaultCore` CI job; the `Windows-Raven` tests use the separate server files supplied by `RavenDB.Embedded`.

## Persistence tests

Persistence tests check assumptions at the persistence seam level by exercising each persister. For local setup details, see [Local testing of persistence providers](testing-persistence.md). For the workflow that smoke tests container images against managed and local databases, see [Container smoke tests](container-smoke-tests.md).

The RavenDB persistence test projects contain an `IndexDefinitionTests` test that approves the definition of every index the persister deploys. The test first deploys the indexes to a new database with the Lucene settings that `DatabaseSetup` uses, so the approved text is the definition a new installation deploys. The indexes inherit Lucene from that database, so a `Configuration` line in the approved file comes from the index definition itself. RavenDB rebuilds an index side by side when its definition changes, and the rebuild of a large database can take days. When the test fails, record the changed indexes in the upgrade guide of the next release before you approve the new definition. An operator who locked an index must unlock it to receive the change. See [Database schema and index changes](guidelines/database-schema-and-index-changes.md) for when such a change can ship.

The RavenDB test servers run with `Indexing.DisableQueryOptimizerGeneratedIndexes`, so a query that would make RavenDB create an auto index throws. Query through a static index instead. Auto indexes have no search engine setting of their own, so the Lucene migration cannot reach them. See the [RavenDB index search engine ADR](decisions/2026-10-20-ravendb-index-search-engine-and-rebuilds.md).

`IndexDeploymentTests` in the same projects deploys each index on its own to a new database and checks that the index uses Lucene. `IndexDeployment` sends all indexes in one call, so an index the server rejects blocks the deployment of every other index.

The SQL Server and PostgreSQL persistence test projects contain a `SlowMigrationOperationApprovals` test. It approves the migration steps that can block writes on a large table: index, primary key, and unique constraint changes, new foreign keys and check constraints, altered columns, raw SQL, and new columns that are NOT NULL with a default or are stored computed columns. Other steps, such as renames and drops of columns, tables, and constraints, are not listed. The test lists these steps for each migration and leaves out steps on a table that the same migration creates, because that table is empty. Raw SQL is always listed. When the test fails because a step changed, record the change in the upgrade guide of the next release before you approve the new list. If a step changed inside an existing migration, for example through a shared SQL constant, add a new migration instead. Databases that already ran the old migration never run it again.

## Transport tests

Transport tests run the transport test suite for each transport.

### Google Cloud Pub/Sub

The `GooglePubSub` tests read their connection string from `ServiceControl_TransportTests_GooglePubSub_ConnectionString`. CI runs them against a Google Cloud project rather than the Pub/Sub emulator, because the emulator delivers headers with empty values that Pub/Sub drops. The job signs in through workload identity federation with the `GCP_WORKLOAD_IDENTITY_PROVIDER` and `GCP_SERVICE_ACCOUNT` repository variables, and creates its resources in the project named by `GOOGLE_CLOUD_PROJECT`. The service account needs the Pub/Sub Editor role (`roles/pubsub.editor`) to create and delete topics and subscriptions.

Each job sets `ResourceNamePrefix` to a prefix built from the run ID, the attempt, and the operating system, so that parallel jobs do not share resources. The last step deletes every subscription and topic with that prefix, even when the tests fail.

A run killed before that step leaves its resources behind. The nightly `Cleanup leaked test resources` workflow ([`clean-test-resources.yml`](../.github/workflows/clean-test-resources.yml)) deletes them, together with those of the [container smoke tests](container-smoke-tests.md). Pub/Sub records no creation time for topics and subscriptions, so the workflow cannot select them by age. Instead it reads the run ID from the `gha-<run id>-` or `gha-sct-<run id>-` prefix, and deletes a resource only when that run exists in this repository and has completed. It skips the resources of a run that is still queued or in progress, so it cannot remove what a running job uses. It also skips run IDs that this repository does not know: GitHub run IDs are unique across repositories, so those resources may belong to another repository that uses the same project.

The test fixtures run in parallel, because each test waits on Pub/Sub administration calls. The shared fixtures reuse fixed names such as `TransportTestDispatcher`, so each fixture adds a segment derived from its class name to the configured prefix. The configured prefix stays at the start of every resource name, so the cleanup step still finds them. More concurrent fixtures create more topics and subscriptions at once; Pub/Sub allows 100 administration operations per second per project.

To run the tests locally against the emulator:

1. Start the emulator: `docker run --rm -p 8085:8085 gcr.io/google.com/cloudsdktool/google-cloud-cli:emulators gcloud beta emulators pubsub start --host-port=0.0.0.0:8085`
2. Set `PUBSUB_EMULATOR_HOST=localhost:8085`.
3. Set `ServiceControl_TransportTests_GooglePubSub_ConnectionString=ProjectId=local-test;EmulatorDetection=EmulatorOnly`.
4. Set `ServiceControl_TESTS_FILTER=GooglePubSub` and run the `ServiceControl.Transports.GooglePubSub.Tests` project.

To run them against a Google Cloud project instead, leave `PUBSUB_EMULATOR_HOST` unset, sign in with `gcloud auth application-default login`, and set `ProjectId` and a personal `ResourceNamePrefix` in the connection string.

## Acceptance tests

Acceptance tests run the full ServiceControl and use the HTTP API to validate results. LearningTransport is used for all tests.

For how to write one that fails when it should, see [Writing acceptance tests](writing-acceptance-tests.md).

### Windows prerequisite: register the event sources

On Windows, every acceptance test fails on first run with:

```
System.Security.SecurityException : The source ServiceControl was not found on computer .,
but some or all event logs could not be searched.  Inaccessible logs: Security.
```

Setup registers a Windows event source, and checking whether one already exists enumerates every event log, including `Security`, which a process without administrator rights cannot read.

Register both sources once, from an **elevated** PowerShell prompt:

```powershell
[System.Diagnostics.EventLog]::CreateEventSource('ServiceControl', 'Application')
[System.Diagnostics.EventLog]::CreateEventSource('ServiceControl.Audit', 'Application')
```

Use the .NET API as shown rather than `New-EventLog`, which is not available in PowerShell 7. Afterwards the tests run normally without elevation, because the lookup finds the registered source before it needs to read `Security`.

## Multi-instance tests

Multi-instance tests validate the interaction between different ServiceControl instances. ServiceControl instances are run in-memory in the same process. LearningTransport is used for all tests.

## Container tests

Container images generated for all builds are pushed to the [GitHub container registry](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry). Once pushed, all images are tested by [starting them all for each supported transport](/src/container-integration-test/).

Containers built by a PR and stored on GitHub Container Registry can be tested locally:

1. [Authenticate to the GitHub Container Registry using a personal access token](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry#authenticating-with-a-personal-access-token-classic).
    - Create a [classic token](https://github.com/settings/tokens). Select the scope for `read:packages`
    - Copy the newly created token text.
    - Run the following command in a terminal:
       ```shell
       docker login ghcr.io
       ```
      Docker prompts for a username (your particular.net email) and a password (the token).
    - Confirm that the login succeeds.
    - Use `docker logout ghcr.io` once the following steps are complete. Consider removing the token from GitHub if you no longer need it.
2. In the terminal, go to [`/docs/test-ghcr-tag`](/docs/test/ghcr-tag).
3. Edit the [`.env` file](/docs/test-ghcr-tag/.env) to specify the PR-based tag (in the form `pr-####`) to test.
4. Run `docker compose up -d`.
5. Open the services at the following URLs:
    * [RabbitMQ Management](http://localhost:15672) (Login: `guest`/`guest`)
    * [RavenDB](http://localhost:8080)
    * [ServiceControl API](http://localhost:33333/api)
    * [Audit API](http://localhost:44444/api)
    * [Monitoring API](http://localhost:33633)
    * [ServicePulse (latest from Docker Hub)](http://localhost:9090)
6. Stop the services using `docker compose down`.

## Container tests using Aspire

The [Particular.Aspire.Hosting.ServicePlatform](https://github.com/Particular/Particular.Aspire.Hosting.ServicePlatform) package integrates the Particular Platform with the Aspire hosting platform. This package configures environment variables to attach the platform. A single-file apphost in [`test-ghcr-tag-aspire`](/docs/test-ghcr-tag-aspire) starts ServiceControl from a prerelease container image.

Containers built by a PR and stored on GitHub Container Registry can be tested locally:

1. Set up your GitHub Container Registry credentials as described in the [Container tests](#container-tests) section above.
2. Install the [Aspire CLI](https://aspire.dev/get-started/install-cli/).
3. Run `aspire update` so that the testing AppHost file `docs/test-ghcr-tag-aspire/AppHost.cs` uses the latest Aspire hosting and RabbitMQ integration packages.
4. Run `aspire run docs/test-ghcr-tag-aspire/AppHost.cs -- tag` to start the application, where `tag` is the PR-based tag (in the form `pr-####`) to test. Without a tag, the command uses the `latest` tag.
5. Open the dashboard from the link in the terminal. The dashboard shows the assigned ports for each service:
    * RabbitMQ Management (Login: `guest`/`guest`)
    * RavenDB
    * ServiceControl API
    * Audit API
    * Monitoring API
    * ServicePulse (latest from Docker Hub)
6. Exit the CLI process. Aspire stops the application automatically.

## Container tests with the testing tool

The [container tests](../tools/testing-tool/TestingTool.ContainerSmokeTests/README.md) start the ServiceControl, audit and monitoring containers from an image tag and run the testing tool's smoke checks against them, using a transport, database and cloud resources that you provide. They run only when `SC_CONTAINER_TESTS_TAG` is set, so a normal test run never starts a container. The README covers the prerequisites, the settings and examples with PostgreSQL and with Amazon SQS and S3. The [Container Smoke Tests workflow](container-smoke-tests.md#container-smoke-tests) provisions dependencies for an explicit list of transport, storage, and body-storage scenarios. It uses Docker Hub images by default, can use GHCR, and requires an image tag except on its scheduled `latest` run.

## Smoke tests with the testing tool

The [testing tool](../tools/testing-tool/README.md#smoke-tests) has a **Smoke tests** tab that sends deterministic messages with a run-specific identifier and verifies custom checks, heartbeats, retries, message editing, redirects, audit data, conversations, sagas, integration events and monitoring data through the ServiceControl APIs. Start it with the Aspire AppHost and `--audit-instances 1`, as described in the [load testing](load-testing.md) page. It complements the [testing scenarios](testing-scenarios.md) checklist: the rows it does not automate stay manual.
