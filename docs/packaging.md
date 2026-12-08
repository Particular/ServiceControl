# Packaging

Each product (ServiceControl, ServiceControl.Monitoring, and ServiceControl.Audit) is packaged into its own versioned zip file in the `zip` folder. These zip files are included as resources in the ServiceControlInstaller.Engine project. ServiceControl Management and the PowerShell module use them to create new app instances.

The zip files minimize duplication to control the overall file size of each installer. The zip file for each app contains only the specific app code and the persistence code unique to that application.

- `ServiceControl.zip`
- `ServiceControl.Audit.zip`
- `ServiceControl.Monitoring.zip`
- `InstanceShared.zip` - Contains the transport assemblies that are shared by each instance, as well as any other assemblies that are shared across all 3 instance zip files, such as `NServiceBus.Core.dll`.
- `RavenDBServer.zip` - Contains the RavenDB server assemblies used by ServiceControl and Audit instances

`RavenDBServer.zip` excludes the native Kafka dependencies `librdkafka.dll`, `librdkafkacpp.dll`, and `libcurl.dll`. ServiceControl does not configure RavenDB's Kafka ETL or sink tasks. The Windows installation engine tests extract this archive and verify document persistence and indexing across a server restart without these libraries.

## The mechanics

The [Microsoft.Build.Artifacts](https://github.com/microsoft/MSBuildSdks/tree/main/src/Artifacts) package defines artifacts that the solution build places into the `deploy` folder. Each project that contributes artifacts has an `Artifact` definition in its project file.
To ensure the correct build order, the `ServiceControlInstaller.Packaging` project needs a `ProjectReference` to every project that has an artifact definition.

Every project that uses the artifacts needs a build-order `ProjectReference` to the `ServiceControlInstaller.Packaging` project. The projects that use the artifacts are:

- The `ServiceControlInstaller.Engine` project to create the above-mentioned required zip files
- The `Particular.PlatformSample.ServiceControl` project to create the Platform sample required NuGet package

## Migration libraries

The data migration code of each primary persister ships as a separate assembly inside that persister's folder: `ServiceControl.Persistence.RavenDB.DataMigration` in `Persisters/RavenDB`, and `ServiceControl.Persistence.EFCore.DataMigration` plus `ServiceControl.Persistence.EFCore.SqlServer.DataMigration` or `ServiceControl.Persistence.EFCore.PostgreSql.DataMigration` in `Persisters/SQLServer` and `Persisters/PostgreSQL`. Each library's `Artifact` copies only its DLL, so a persister folder keeps its single `deps.json`. The persister's `deps.json` does not list these libraries, so `PersistenceFactory` loads them from the folder into the persister's load context, as the manifest's `MigrationAssemblyName` says. The host project has build-order references to the libraries in `ProjectReferences.Persisters.Primary.props` and never references their assemblies. In development, each library also copies itself into its persisters' `bin` folders, where `DevelopmentPersistenceLocations` finds the manifests. A test project that loads a persister in the default load context references the migration libraries directly. `PrimaryDeploymentPackageTests` checks the folder layout.

## Shared AWS SDK assemblies

The ServiceControl and ServiceControl.Audit hosts reference `AWSSDK.SecurityToken`, which also brings `AWSSDK.Core` into the host dependency graph. `PluginAssemblyLoadContext` prefers compatible host assemblies, so the SQS transport and persisters share Core and Security Token Service (STS) types. This sharing matters for web identity (EKS IRSA) and assume-role credentials: the [AWS SDK searches loaded assemblies by name](https://github.com/aws/aws-sdk-net/blob/4.0.103.0/sdk/src/Core/Amazon.Runtime/Internal/ServiceClientHelpers.cs), across load contexts. Selecting another plugin's STS assembly with a private Core copy produces incompatible credential types. `SharedAwsSdkTests` checks the packaged host dependencies and type sharing across transport and persister contexts.

## Assembly version mismatches

There can be an issue when the main instance folder and the selected transport/persister component each have a copy of the same assembly but reference different versions. At install time, one of the two versions is copied into the instance binary folder, and the instance may fail at runtime.

To prevent this, the unit test `DeploymentPackageTests.DuplicateAssemblyShouldHaveMatchingVersions` checks assemblies that could be deployed twice. The test passes if their versions match. Otherwise it fails with:

```
  Component assembly version mismatch detected
  Expected: <empty>
  But was:  < "System.Memory.dll has a different version in Instance/ServiceControl compared to Transports/RabbitMQ. Add the package to Directory.Packages.props to ensure the same version is used everywhere: 4.6.31308.01 | 4.6.28619.01", "System.Memory.dll has a different version in Transports/RabbitMQ compared to Instance/ServiceControl. Add the package to Directory.Packages.props to ensure the same version is used everywhere: 4.6.28619.01 | 4.6.31308.01" >
```

### How to resolve

The repo uses [NuGet central package management](https://learn.microsoft.com/en-us/nuget/consume-packages/central-package-management) so that each project uses the same version of a dependency. When the test fails with a version mismatch, add the package that provides the assembly to the `Versions to pin transitive references` ItemGroup in the `Directory.packages.props` file.