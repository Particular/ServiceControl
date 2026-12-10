namespace Tests
{
    using System.IO;
    using System.Linq;
    using System.Text.Json;
    using NUnit.Framework;

    [TestFixture]
    public class PrimaryDeploymentPackageTests
    {
        public PrimaryDeploymentPackageTests()
        {
            deploymentPackage = DeploymentPackage.All.Single(d => d.ServiceName == "ServiceControl");
        }

        [Test]
        public void Should_package_storages_individually()
        {
            var expectedPersisters = new[] {
                "RavenDB", "SQLServer", "RavenDB35", "PostgreSQL"
            };

            var persisters = deploymentPackage.DeploymentUnits.Where(u => u.Category == "Persisters");

            Assert.That(persisters.Select(d => d.Name), Is.EquivalentTo(expectedPersisters), $"Expected Persisters folder to contain {string.Join(',', expectedPersisters)}");

            foreach (var persister in persisters)
            {
                Assert.That(persister.Files.Any(f => f.Name.EndsWith(".config")), Is.False, $"{persister.Name} contains a config file");
                Assert.That(persister.Files.Any(f => f.Name == "persistence.manifest"), Is.True, $"{persister.Name} doesn't contain a persistence.manifest file");
            }
        }

        // The migration libraries ship as bare assemblies beside the persister, which is how the persister folder keeps its single deps.json
        [Test]
        public void Should_package_migration_libraries_without_a_second_deps_file()
        {
            var persisters = deploymentPackage.DeploymentUnits.Where(u => u.Category == "Persisters" && u.Files.Any(f => f.Name.EndsWith(".deps.json")));
            var withMigration = 0;

            foreach (var persister in persisters)
            {
                Assert.That(persister.Files.Count(f => f.Name.EndsWith(".deps.json")), Is.EqualTo(1), $"{persister.Name} must keep the one deps.json of its persister assembly");

                using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(persister.Directory.FullName, "persistence.manifest")));
                if (!manifest.RootElement.TryGetProperty("MigrationAssemblyName", out var migrationAssembly))
                {
                    continue;
                }

                withMigration++;
                Assert.That(persister.Files.Select(f => f.Name), Does.Contain($"{migrationAssembly.GetString()}.dll"), $"{persister.Name} must ship the migration library its manifest names");

                if (persister.Name is "SQLServer" or "PostgreSQL")
                {
                    Assert.That(persister.Files.Select(f => f.Name), Does.Contain("ServiceControl.Persistence.EFCore.DataMigration.dll"), $"{persister.Name} must ship the shared EF Core migration library");
                }
            }

            Assert.That(withMigration, Is.EqualTo(3), "RavenDB, SQL Server and PostgreSQL each name a migration library");
        }

        readonly DeploymentPackage deploymentPackage;
    }
}