namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using NUnit.Framework;
using Testcontainers.MsSql;

/// <summary>
/// The databases of the persistence tests. A connection string in the environment wins, as in the other persistence suites,
/// and otherwise a container starts. See docs/testing-persistence.md.
/// </summary>
static class TestDatabases
{
    public const string SqlServerVariable = "ServiceControl_Persistence_SqlServer_ConnectionString";
    const string DatabaseName = "ServiceControlTests";

    static readonly SemaphoreSlim sqlServerGate = new(1, 1);
    static MsSqlContainer sqlServer;
    static string sqlServerConnectionString;

    public static async Task<string> SqlServer(CancellationToken cancellationToken = default)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(SqlServerVariable);
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            return fromEnvironment;
        }

        await sqlServerGate.WaitAsync(cancellationToken);
        try
        {
            if (sqlServerConnectionString is null)
            {
                sqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
                await sqlServer.StartAsync(cancellationToken);

                await using var connection = new SqlConnection(sqlServer.GetConnectionString());
                await connection.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}]";
                await command.ExecuteNonQueryAsync(cancellationToken);

                sqlServerConnectionString = new SqlConnectionStringBuilder(sqlServer.GetConnectionString()) { InitialCatalog = DatabaseName }.ConnectionString;
            }

            return sqlServerConnectionString;
        }
        finally
        {
            sqlServerGate.Release();
        }
    }

    public static async Task Stop()
    {
        if (sqlServer is not null)
        {
            await sqlServer.DisposeAsync();
        }
    }

    public static async Task DropSqlServerSchema(string connectionString, string schema)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
            DECLARE @sql nvarchar(max) = N'';
            SELECT @sql = @sql + N'DROP TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N';'
            FROM sys.tables t JOIN sys.schemas s ON t.schema_id = s.schema_id WHERE s.name = @schema;
            IF SCHEMA_ID(@schema) IS NOT NULL SET @sql = @sql + N'DROP SCHEMA ' + QUOTENAME(@schema) + N';';
            EXEC sp_executesql @sql;
            """;
        command.Parameters.AddWithValue("@schema", schema);
        await command.ExecuteNonQueryAsync();
    }
}

[SetUpFixture]
class StopTestDatabases
{
    [OneTimeTearDown]
    public static Task Stop() => TestDatabases.Stop();
}