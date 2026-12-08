namespace ServiceControl.Migration.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using ServiceBus.Management.Infrastructure.Settings;
using ServiceControl.Infrastructure;
using ServiceControl.Hosting.Commands;
using ServiceControl.Persistence;
using ServiceControl.Persistence.DataMigration;

[TestFixture(MigrationTestTarget.SqlServer)]
[TestFixture(MigrationTestTarget.PostgreSql)]
[NonParallelizable]
class TwoPersistersInOneProcessTests(string persisterType)
{
    Settings settings;
    string bodyStoragePath;
    string schema;
    bool schemaApplied;

    [SetUp]
    public async Task SetUp()
    {
        schema = MigrationTestTarget.NewSchema();
        bodyStoragePath = Path.Combine(TestContext.CurrentContext.WorkDirectory, "Bodies", Guid.NewGuid().ToString("n"));

        // Both persistence configurations read ErrorRetentionPeriod through the settings reader rather
        // than off the Settings object, so the constructor argument below does not satisfy either of them.
        SetVariable("SERVICECONTROL_ERRORRETENTIONPERIOD", "10.00:00:00");
        // Registering the persistence never connects, so any connection string satisfies it.
        SetVariable("SERVICECONTROL_DATABASE_CONNECTIONSTRING", await MigrationTestTarget.ConnectionString(persisterType));
        SetVariable(MigrationTestTarget.SchemaVariable, schema);
        SetVariable("SERVICECONTROL_MESSAGEBODY_STORAGETYPE", "FileSystem");
        SetVariable("SERVICECONTROL_MESSAGEBODY_FILESYSTEM_STORAGEPATH", bodyStoragePath);
        SetVariable("SERVICECONTROL_RAVENDB_CONNECTIONSTRING", MigrationSourceServer.ServerUrl);
        SetVariable("SERVICECONTROL_RAVENDB_DATABASENAME", MigrationSourceServer.PrimaryDatabase);
        SetVariable("LICENSINGCOMPONENT_RAVENDB_THROUGHPUTDATABASENAME", MigrationSourceServer.ThroughputDatabase);

        settings = new Settings(storageType: persisterType, forwardErrorMessages: false, errorRetentionPeriod: TimeSpan.FromDays(10));
    }

    [TearDown]
    public async Task TearDown()
    {
        if (schemaApplied)
        {
            await MigrationTestTarget.DropSchema(persisterType, schema);
        }

        foreach (var name in variables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        variables.Clear();
    }

    [Test]
    public async Task A_source_and_a_target_load_side_by_side_and_share_one_type_identity()
    {
        Assert.That(settings.AssemblyLoadContextResolver(typeof(Settings).Assembly.Location), Is.InstanceOf<PluginAssemblyLoadContext>(),
            "This test is meaningless if the resolver is pinned to AssemblyLoadContext.Default the way every acceptance test pins it.");

        var services = new ServiceCollection();
        services.AddPersistence(settings);
        var targetSettings = settings.PersisterSpecificSettings;

        await using var source = await PersistenceFactory.OpenMigrationSource(settings);

        var sourceContext = AssemblyLoadContext.GetLoadContext(source.GetType().Assembly);
        var targetContext = AssemblyLoadContext.GetLoadContext(settings.PersisterSpecificSettings.GetType().Assembly);

        Assert.Multiple(() =>
        {
            Assert.That(sourceContext, Is.Not.SameAs(AssemblyLoadContext.Default),
                "The RavenDB persister must load into its own plugin context, or this proves nothing.");
            Assert.That(targetContext, Is.Not.SameAs(AssemblyLoadContext.Default),
                "The target persister must be isolated too, otherwise only one half of the pairing is being tested.");
            Assert.That(sourceContext, Is.Not.SameAs(targetContext),
                "Source and target must land in separate contexts. That separation is the whole feature, and nothing else here asserts it.");
            Assert.That(settings.PersisterSpecificSettings, Is.SameAs(targetSettings),
                "Opening a source must leave the target's settings object exactly where it was.");
        });

        Assert.That(source.Configuration.Single(value => value.Label == "Primary database").Value, Is.EqualTo(MigrationSourceServer.PrimaryDatabase),
            "The source read its own RavenDB settings rather than the target's.");
    }

    [Test]
    public async Task Each_migration_library_loads_into_the_context_of_the_persister_it_belongs_to()
    {
        var services = new ServiceCollection();
        services.AddPersistence(settings);
        var targetContext = AssemblyLoadContext.GetLoadContext(settings.PersisterSpecificSettings.GetType().Assembly);

        await using var source = await PersistenceFactory.OpenMigrationSource(settings);
        var sourceContext = AssemblyLoadContext.GetLoadContext(source.GetType().Assembly);

        var targetType = services.Last(descriptor => descriptor.ServiceType == typeof(IMigrationTarget)).ImplementationType;
        var dialectType = services.Last(descriptor => descriptor.ServiceType.Name == "IMigrationSqlDialect").ImplementationType;
        var providerAssembly = settings.PersisterSpecificSettings.GetType().Assembly.GetName().Name;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.GetType().Assembly.GetName().Name, Is.EqualTo("ServiceControl.Persistence.RavenDB.DataMigration"));
            Assert.That(LoadedAssemblies(sourceContext), Does.Contain("ServiceControl.Persistence.RavenDB"),
                "The source library must resolve its persister inside its own context instead of loading a second copy somewhere else.");

            Assert.That(targetType.Assembly.GetName().Name, Is.EqualTo("ServiceControl.Persistence.EFCore.DataMigration"));
            Assert.That(dialectType.Assembly.GetName().Name, Is.EqualTo($"{providerAssembly}.DataMigration"));
            Assert.That(AssemblyLoadContext.GetLoadContext(targetType.Assembly), Is.SameAs(targetContext));
            Assert.That(AssemblyLoadContext.GetLoadContext(dialectType.Assembly), Is.SameAs(targetContext));
            Assert.That(LoadedAssemblies(targetContext), Does.Contain(providerAssembly).And.Contain("ServiceControl.Persistence.EFCore"));

            Assert.That(typeof(IMigrationTarget).IsAssignableFrom(targetType),
                "The target must implement the host's contract, which means the contract resolved to the host's assembly and not to a copy in the persister's context.");
            Assert.That(AssemblyLoadContext.GetLoadContext(typeof(IMigrationTarget).Assembly), Is.SameAs(AssemblyLoadContext.Default));
            Assert.That(LoadedAssemblies(targetContext), Does.Not.Contain("ServiceControl.Persistence").And.Not.Contain("ServiceControl.Persistence.RavenDB"));
            Assert.That(LoadedAssemblies(sourceContext), Does.Not.Contain("ServiceControl.Persistence").And.Not.Contain("ServiceControl.Persistence.EFCore"));
        }
    }

    [Test]
    public async Task A_row_copies_from_the_source_context_into_the_target_context()
    {
        await MigrationTestTarget.ApplySchema(settings);
        schemaApplied = true;

        await using var app = MigrationCommandHost.CreateBuilder(settings).Build();
        await using var source = await PersistenceFactory.OpenMigrationSource(settings);
        var target = app.Services.GetRequiredService<IMigrationTarget>();
        await target.Open();

        var engine = new MigrationEngine(source, target, app.Services.GetRequiredService<IMigrationCheckpointStore>(), TimeProvider.System,
            MigrationEngineOptions.FromSettings(Settings.SettingsRootNamespace), app.Services.GetRequiredService<ILogger<MigrationEngine>>());
        var category = MigrationCategoryRegistry.Find(MigrationCategoryIds.EndpointSettings);

        // Endpoint settings wait for the known endpoints, which the source holds none of.
        await engine.RunCategoryAsync(MigrationCategoryRegistry.Find(MigrationCategoryIds.KnownEndpoints));
        var checkpoint = await engine.RunCategoryAsync(category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssemblyLoadContext.GetLoadContext(source.GetType().Assembly), Is.Not.SameAs(AssemblyLoadContext.GetLoadContext(target.GetType().Assembly)));
            Assert.That(checkpoint.State, Is.EqualTo(MigrationCategoryState.Complete), checkpoint.LastError);
            Assert.That(checkpoint.CopiedCount, Is.GreaterThan(0), "The seeded EndpointSettings row must cross from the source's context into the target's.");
            Assert.That(await target.Count(category), Is.EqualTo(await source.Count(category, null)));
        }
    }

    [Test]
    public void Asking_a_SQL_persister_for_maintenance_mode_is_still_refused()
    {
        var refusal = Assert.Throws<Exception>(() => PersistenceFactory.Create(settings, maintenanceMode: true));

        Assert.That(refusal.Message, Does.Contain("Maintenance mode is not supported").And.Contain(persisterType),
            "PersistenceFactory's SupportsMaintenanceMode guard is what turns a persister mismatch into a sentence instead of a cast exception. A restructure that drops it compiles and passes every other test.");
    }

    static IEnumerable<string> LoadedAssemblies(AssemblyLoadContext context) => context.Assemblies.Select(assembly => assembly.GetName().Name).ToArray();

    void SetVariable(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        variables.Add(name);
    }

    readonly List<string> variables = [];
}
