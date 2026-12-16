namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using ServiceControl.PostgreSql.TokenAuthentication;
using ServiceControl.TimeoutManagement.Persistence;
using ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;
using static ServiceControl.TimeoutManagement.Tests.TestData;

[TestFixture]
class PostgreSqlTokenAuthenticationTests
{
    [TestCase("Token Authentication=AzureEntraId;Token Scope=https://ossrdbms-aad.database.windows.net/.default")]
    [TestCase("Token Authentication=AwsRdsIam")]
    public async Task Stores_timeouts_asking_for_a_token_on_new_connections(string keywords)
    {
        var builder = new NpgsqlConnectionStringBuilder(await TestDatabases.PostgreSql());
        var password = builder.Password ?? string.Empty;
        builder.Remove("Password");
        var schema = $"sc_tm_{Guid.NewGuid():n}";
        var tokenProvider = new CountingTokenProvider(password);

        try
        {
            await using var provider = BuildServiceProvider($"{builder.ConnectionString};{keywords}", schema, tokenProvider);

            await provider.GetRequiredService<ITimeoutManagementDatabaseMigrator>().ApplyMigrations();
            var store = provider.GetRequiredService<ITimeoutManagementStore>();
            await store.Ingest([Event(TimeoutEventType.Requested)]);
            var stored = await store.Get("t1", TimeSpan.Zero, Now);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(stored, Is.Not.Null);
                Assert.That(tokenProvider.Calls, Is.GreaterThan(0), "connections take their password from the token provider");
                Assert.That(tokenProvider.Username, Is.EqualTo(builder.Username));
            }
        }
        finally
        {
            await TestDatabases.DropPostgreSqlSchema(await TestDatabases.PostgreSql(), schema);
        }
    }

    [Test]
    public void Registers_a_data_source_of_its_own_only_with_token_authentication()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RegisteredServices("Host=localhost;Username=sc"), Has.None.EqualTo(typeof(TimeoutsDataSource)));
            Assert.That(RegisteredServices("Host=localhost;Username=sc;Token Authentication=AwsRdsIam"), Has.One.EqualTo(typeof(TimeoutsDataSource)));
            Assert.That(RegisteredServices("Host=localhost;Username=sc;Token Authentication=AwsRdsIam"), Has.None.EqualTo(typeof(NpgsqlDataSource)),
                "the primary registers NpgsqlDataSource for its own connection string");
        }
    }

    [Test]
    public async Task Disposes_the_data_source_with_the_container()
    {
        var provider = BuildServiceProvider("Host=localhost;Username=sc;Token Authentication=AwsRdsIam", "timeouts", new CountingTokenProvider("unused"));
        var dataSource = provider.GetRequiredService<TimeoutsDataSource>().DataSource;

        await provider.DisposeAsync();

        Assert.ThrowsAsync<ObjectDisposedException>(async () => await dataSource.OpenConnectionAsync());
    }

    [Test]
    public void A_password_with_token_authentication_is_refused()
    {
        var exception = Assert.Catch(() => new PostgreSqlTimeoutManagementPersistenceConfiguration().Create(
            new TimeoutManagementStorageSettings { ConnectionString = "Host=localhost;Username=sc;Password=x;Token Authentication=AwsRdsIam", Schema = "timeouts" }));

        Assert.That(exception.Message, Does.Contain("Password cannot be combined with Token Authentication"));
    }

    static ServiceProvider BuildServiceProvider(string connectionString, string schema, IPostgreSqlTokenProvider tokenProvider)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(tokenProvider);
        new PostgreSqlTimeoutManagementPersistenceConfiguration()
            .Create(new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = schema })
            .AddPersistence(services);
        return services.BuildServiceProvider();
    }

    static Type[] RegisteredServices(string connectionString)
    {
        var services = new ServiceCollection();
        var persistence = new PostgreSqlTimeoutManagementPersistenceConfiguration()
            .Create(new TimeoutManagementStorageSettings { ConnectionString = connectionString, Schema = "timeouts" });
        persistence.AddPersistence(services);
        persistence.AddInstaller(services);
        return [.. services.Select(descriptor => descriptor.ServiceType)];
    }

    sealed class CountingTokenProvider(string password) : IPostgreSqlTokenProvider
    {
        int calls;

        public int Calls => Volatile.Read(ref calls);

        public string Username { get; private set; }

        public ValueTask<string> GetToken(NpgsqlConnectionStringBuilder settings, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref calls);
            Username = settings.Username;
            return ValueTask.FromResult(password);
        }
    }
}
