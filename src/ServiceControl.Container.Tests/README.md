# Container tests

Starts the packaged ServiceControl primary, audit and monitoring containers from an image tag and runs the [testing tool](/tools/testing-tool/README.md) smoke checks against them. The tool is hosted in the test process and uses the same transport as the containers.

The suite starts nothing else. The transport, the database and any cloud resources must exist already, and the settings that point the containers at them are passed through untouched.

The tests run only when `ServiceControl_TESTS_FILTER` contains `Container`, and the container tests skip when `SC_CONTAINER_TESTS_TAG` is not set.

## Settings

| Variable | Meaning |
| --- | --- |
| `SC_CONTAINER_TESTS_TAG` | Image tag for all three images. Required |
| `SC_CONTAINER_TESTS_REGISTRY` | Registry path of the images, default `ghcr.io/particular`. Use it for locally built images |
| `SC_CONTAINER_TESTS_CONFIG` | A `.env` (`KEY=VALUE`) or `.json` (`{"KEY":"VALUE"}`) file of environment variables for all containers |
| `SC_CONTAINER_TESTS_PRIMARY_*`, `SC_CONTAINER_TESTS_AUDIT_*`, `SC_CONTAINER_TESTS_MONITORING_*` | Environment variables for one container. The prefix is removed. They override the common settings |
| `SC_CONTAINER_TESTS_MOUNTS` | Bind mounts for all containers, `host:container[:ro]`, separated by `;`. For example an AWS profile or a web identity token file |
| `TRANSPORTTYPE`, `CONNECTIONSTRING` | The transport. Read from the process environment or the config file. The containers get them, and the tests' endpoint connects with them |

Precedence, last wins: the suite's defaults, the common settings, the container's own settings. The suite's defaults are `REMOTEINSTANCES` (primary to audit), `SERVICECONTROL_ALLOWMESSAGEEDITING` and `SERVICECONTROL_ENABLEEXTERNALINTEGRATIONSPUBLISHING` on the primary, which the smoke checks need.

The suite fails before starting anything when the transport is missing or is the Learning transport, because the containers could not share its folder with the tests. The tool's transport is the common `TRANSPORTTYPE`/`CONNECTIONSTRING`. See the tool's [Transport](/tools/testing-tool/README.md#transport) section for the connection strings it accepts. The tool supports fewer transports than ServiceControl does.

## Example

```bash
export ServiceControl_TESTS_FILTER=Container
export SC_CONTAINER_TESTS_TAG=pr-1234
export TRANSPORTTYPE=PostgreSQL
export CONNECTIONSTRING='Host=db;Database=sc;Username=sc;Password=...'
export SC_CONTAINER_TESTS_CONFIG=./containers.env   # STORAGETYPE, DATABASE_CONNECTIONSTRING, PARTICULARSOFTWARE_LICENSE ...
dotnet test src/ServiceControl.Container.Tests
```

Container logs are printed when the run ends, and when the containers fail to start.
