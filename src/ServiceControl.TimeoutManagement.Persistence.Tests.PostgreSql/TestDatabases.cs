namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NUnit.Framework;
using Testcontainers.PostgreSql;

/// <summary>
/// The databases of the persistence tests. A connection string in the environment wins, as in the other persistence suites,
/// and otherwise a container starts. See docs/testing-persistence.md.
/// </summary>
static class TestDatabases
{
    public const string PostgreSqlVariable = "ServiceControl_Persistence_PostgreSql_ConnectionString";

    static readonly SemaphoreSlim postgreSqlGate = new(1, 1);
    static PostgreSqlContainer postgreSql;
    static string postgreSqlConnectionString;

    public static async Task<string> PostgreSql(CancellationToken cancellationToken = default)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(PostgreSqlVariable);
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            return fromEnvironment;
        }

        await postgreSqlGate.WaitAsync(cancellationToken);
        try
        {
            if (postgreSqlConnectionString is null)
            {
                postgreSql = new PostgreSqlBuilder("postgres:16").WithDatabase("servicecontroltests").Build();
                await postgreSql.StartAsync(cancellationToken);
                postgreSqlConnectionString = postgreSql.GetConnectionString();
            }

            return postgreSqlConnectionString;
        }
        finally
        {
            postgreSqlGate.Release();
        }
    }

    public static async Task Stop()
    {
        if (postgreSql is not null)
        {
            await postgreSql.DisposeAsync();
        }
    }

    public static async Task DropPostgreSqlSchema(string connectionString, string schema)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
        await command.ExecuteNonQueryAsync();
    }
}

[SetUpFixture]
class StopTestDatabases
{
    [OneTimeTearDown]
    public static Task Stop() => TestDatabases.Stop();
}