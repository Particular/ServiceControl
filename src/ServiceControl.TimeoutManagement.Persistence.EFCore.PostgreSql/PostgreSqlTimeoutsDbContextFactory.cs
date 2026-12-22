namespace ServiceControl.TimeoutManagement.Persistence.EFCore.PostgreSql;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

/// <summary>Design-time factory for dotnet-ef, for example <c>dotnet ef migrations add</c>.</summary>
public class PostgreSqlTimeoutsDbContextFactory : IDesignTimeDbContextFactory<PostgreSqlTimeoutsDbContext>
{
    public PostgreSqlTimeoutsDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("SERVICECONTROL_DATABASE_CONNECTIONSTRING")
            ?? "Host=localhost;Database=servicecontrol;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<PostgreSqlTimeoutsDbContext>();
        optionsBuilder.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable(TimeoutsDbContext.MigrationsHistoryTableName));

        return new PostgreSqlTimeoutsDbContext(optionsBuilder.Options);
    }
}
