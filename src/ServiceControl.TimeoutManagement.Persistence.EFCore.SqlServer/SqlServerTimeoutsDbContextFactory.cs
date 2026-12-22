namespace ServiceControl.TimeoutManagement.Persistence.EFCore.SqlServer;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

/// <summary>Design-time factory for dotnet-ef, for example <c>dotnet ef migrations add</c>.</summary>
public class SqlServerTimeoutsDbContextFactory : IDesignTimeDbContextFactory<SqlServerTimeoutsDbContext>
{
    public SqlServerTimeoutsDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("SERVICECONTROL_DATABASE_CONNECTIONSTRING")
            ?? "Server=localhost;Database=ServiceControl;Trusted_Connection=True;TrustServerCertificate=True";

        var optionsBuilder = new DbContextOptionsBuilder<SqlServerTimeoutsDbContext>();
        optionsBuilder.UseSqlServer(connectionString, sql => sql.MigrationsHistoryTable(TimeoutsDbContext.MigrationsHistoryTableName));

        return new SqlServerTimeoutsDbContext(optionsBuilder.Options);
    }
}
