namespace ServiceControl.TimeoutManagement.Tests.Persistence;

using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NUnit.Framework;
using Particular.Approvals;
using ServiceControl.TimeoutManagement.Persistence.EFCore;
using ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;
using ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

/// <summary>
/// The schema of the timeout component is a decision of the pull request that changes it. These tests fail when the model and the migrations drift
/// apart, and approve the SQL a new database receives. See docs/guidelines/database-schema-and-index-changes.md.
/// </summary>
[TestFixture]
class MigrationTests
{
    static SqlServerTimeoutsDbContext SqlServer() =>
        new(new DbContextOptionsBuilder<SqlServerTimeoutsDbContext>()
            .UseSqlServer("Server=unused;Database=unused", o => o.MigrationsHistoryTable(TimeoutsDbContext.MigrationsHistoryTableName)).Options);

    static PostgreSqlTimeoutsDbContext PostgreSql() =>
        new(new DbContextOptionsBuilder<PostgreSqlTimeoutsDbContext>()
            .UseNpgsql("Host=unused;Database=unused", o => o.MigrationsHistoryTable(TimeoutsDbContext.MigrationsHistoryTableName)).Options);

    [Test]
    public void The_sql_server_migrations_match_the_model()
    {
        using var db = SqlServer();
        Assert.That(db.Database.HasPendingModelChanges(), Is.False, "Add a migration for the model change");
    }

    [Test]
    public void The_postgresql_migrations_match_the_model()
    {
        using var db = PostgreSql();
        Assert.That(db.Database.HasPendingModelChanges(), Is.False, "Add a migration for the model change");
    }

    [Test]
    public void The_sql_server_schema_script_is_approved()
    {
        using var db = SqlServer();
        Approver.Verify(Script(db), scenario: "SqlServer");
    }

    [Test]
    public void The_postgresql_schema_script_is_approved()
    {
        using var db = PostgreSql();
        Approver.Verify(Script(db), scenario: "PostgreSql");
    }

    static string Script(DbContext db) => db.GetService<IMigrator>().GenerateScript().Replace("\r\n", "\n", StringComparison.Ordinal);
}
