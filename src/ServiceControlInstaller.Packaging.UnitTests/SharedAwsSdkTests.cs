namespace Tests
{
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.Loader;
    using System.Text.Json;
    using Amazon.Runtime;
    using Amazon.Runtime.Internal;
    using Amazon.SecurityToken;
    using NUnit.Framework;
    using ServiceControl.Infrastructure;

    [TestFixtureSource(nameof(PackagesWithPersistence))]
    public class SharedAwsSdkTests(DeploymentPackage deploymentPackage)
    {
        static IEnumerable<DeploymentPackage> PackagesWithPersistence => DeploymentPackage.All
            .Where(package => package.DeploymentUnits.Any(unit => unit.Category == "Persisters"));

        [Test]
        public void Instance_should_package_shared_AWS_dependencies()
        {
            var instanceFiles = deploymentPackage.DeploymentUnits.Single(u => u.Category == "Instance").Files.Select(f => f.Name);
            Assert.That(instanceFiles, Is.SupersetOf(["AWSSDK.Core.dll", "AWSSDK.SecurityToken.dll"]));

            var depsPath = Path.Combine(deploymentPackage.Directory.FullName, deploymentPackage.ServiceName + ".deps.json");
            using var dependencies = JsonDocument.Parse(File.ReadAllText(depsPath));
            var libraries = dependencies.RootElement.GetProperty("libraries").EnumerateObject().Select(library => library.Name.Split('/')[0]);
            Assert.That(libraries, Is.SupersetOf(["AWSSDK.Core", "AWSSDK.SecurityToken"]));
        }

        [Test]
        public void Plugins_should_share_AWS_Core_and_create_STS_config()
        {
            var plugins = new[] { PluginPath("Transports", "AmazonSQS"), PluginPath("Persisters", "PostgreSQL") };

            foreach (var plugin in plugins)
            {
                var context = new PluginAssemblyLoadContext(plugin);
                var core = context.LoadFromAssemblyName(new AssemblyName("AWSSDK.Core"));
                var securityToken = context.LoadFromAssemblyName(new AssemblyName("AWSSDK.SecurityToken"));

                Assert.That(core, Is.SameAs(typeof(AmazonServiceClient).Assembly));
                Assert.That(AssemblyLoadContext.GetLoadContext(core), Is.SameAs(AssemblyLoadContext.Default));
                Assert.That(securityToken, Is.SameAs(typeof(AmazonSecurityTokenServiceClient).Assembly));
                Assert.That(ServiceClientHelpers.CreateServiceConfig("AWSSDK.SecurityToken", "Amazon.SecurityToken.AmazonSecurityTokenServiceConfig"), Is.TypeOf<AmazonSecurityTokenServiceConfig>());
            }
        }

        string PluginPath(string category, string name)
        {
            var directory = Path.Combine(deploymentPackage.Directory.FullName, category, name);
            var depsFile = Directory.GetFiles(directory, "*.deps.json").Single();
            return depsFile[..^".deps.json".Length] + ".dll";
        }
    }
}
