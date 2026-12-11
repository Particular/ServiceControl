namespace ServiceControl.TimeoutManagement.Persistence.EFCore;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ServiceControl.TimeoutManagement.Persistence;

public abstract class TimeoutsDbContext(DbContextOptions options) : DbContext(options)
{
    public const string MigrationsHistoryTableName = "__TimeoutsMigrationsHistory";

    /// <summary>
    /// The configured schema. Null at design time, which keeps the model identical to the one the migrations were
    /// scaffolded against. The host always passes one, and it defaults to <c>timeouts</c>.
    /// </summary>
    public string? Schema { get; } = options.FindExtension<TimeoutsSchemaOptionsExtension>()?.Schema;

    public DbSet<TimeoutEntity> Timeouts { get; set; } = null!;
    public DbSet<TimeoutHistoryEntity> History { get; set; } = null!;
    public DbSet<TimeoutOperationEntity> Operations { get; set; } = null!;
    public DbSet<SagaTombstoneEntity> SagaTombstones { get; set; } = null!;
    public DbSet<ParkedMessageEntity> Parked { get; set; } = null!;
    public DbSet<EndpointInstanceEntity> EndpointInstances { get; set; } = null!;
    public DbSet<LeaseEntity> Leases { get; set; } = null!;
    public DbSet<ComponentStateEntity> ComponentState { get; set; } = null!;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder.EnableDetailedErrors();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        if (Schema is not null)
        {
            modelBuilder.HasDefaultSchema(Schema);
        }

        modelBuilder.Entity<TimeoutEntity>(e =>
        {
            e.ToTable("ActiveTimeouts");
            e.HasKey(x => x.TimeoutId);
            IdColumn(e.Property(x => x.TimeoutId), TimeoutFieldLimits.Id);
            e.Property(x => x.EndpointName).HasMaxLength(TimeoutFieldLimits.Name);
            e.Property(x => x.SagaType).HasMaxLength(TimeoutFieldLimits.Name);
            IdColumn(e.Property(x => x.SagaId), TimeoutFieldLimits.Id);
            e.Property(x => x.TimeoutType).HasMaxLength(TimeoutFieldLimits.Name);
            e.Property(x => x.ControlQueue).HasMaxLength(TimeoutFieldLimits.Queue);
            e.Property(x => x.ControlCommands).HasDefaultValue(true);
            e.Property(x => x.Routing).HasMaxLength(TimeoutFieldLimits.Routing);
            IdColumn(e.Property(x => x.MessageId), TimeoutFieldLimits.Id);
            e.Property(x => x.CorrelationValue).HasMaxLength(TimeoutFieldLimits.CorrelationValue);
            e.Property(x => x.PayloadContentType).HasMaxLength(TimeoutFieldLimits.ContentType);

            // Pending timeouts by due time answer the list, the overdue count and the groups.
            e.HasIndex(x => new { x.State, x.DueUtc });
            e.HasIndex(x => new { x.EndpointName, x.State, x.DueUtc });
            // Saga completion finds the timeouts of one saga.
            e.HasIndex(x => new { x.EndpointName, x.SagaId });
            // Retention finds terminal rows that are old enough.
            e.HasIndex(x => new { x.State, x.TerminalUtc });
        });

        modelBuilder.Entity<TimeoutHistoryEntity>(e =>
        {
            e.ToTable("TimeoutHistory");
            IdColumn(e.Property(x => x.TimeoutId), TimeoutFieldLimits.Id);
            IdColumn(e.Property(x => x.OperationKey), TimeoutFieldLimits.Id);
            IdColumn(e.Property(x => x.OperationId), TimeoutFieldLimits.Id);
            e.Property(x => x.Reason).HasMaxLength(TimeoutFieldLimits.Reason);
            e.Property(x => x.RequestedChange).HasMaxLength(TimeoutFieldLimits.Reason);
            ConfigureHistory(e);
        });

        modelBuilder.Entity<TimeoutOperationEntity>(e =>
        {
            e.ToTable("Operations");
            e.HasKey(x => x.OperationId);
            IdColumn(e.Property(x => x.OperationId), TimeoutFieldLimits.Id);
            IdColumn(e.Property(x => x.TimeoutId), TimeoutFieldLimits.Id);
            e.Property(x => x.Reason).HasMaxLength(TimeoutFieldLimits.Reason);
            e.HasIndex(x => new { x.TimeoutId, x.Status });
            e.HasIndex(x => x.CreatedUtc);
        });

        modelBuilder.Entity<SagaTombstoneEntity>(e =>
        {
            e.ToTable("SagaTombstones");
            e.HasKey(x => new { x.EndpointName, x.SagaId });
            e.Property(x => x.EndpointName).HasMaxLength(TimeoutFieldLimits.Name);
            IdColumn(e.Property(x => x.SagaId), TimeoutFieldLimits.Id);
            e.HasIndex(x => x.CreatedUtc);
        });

        modelBuilder.Entity<ParkedMessageEntity>(e =>
        {
            e.ToTable("Parked");
            e.HasKey(x => x.Seq);
            e.Property(x => x.Seq).ValueGeneratedOnAdd();
            e.Property(x => x.Protocol).HasMaxLength(TimeoutFieldLimits.Protocol);
            e.Property(x => x.MessageType).HasMaxLength(TimeoutFieldLimits.Name);
            e.Property(x => x.EndpointName).HasMaxLength(TimeoutFieldLimits.Name);
            e.Property(x => x.HostId).HasMaxLength(TimeoutFieldLimits.Id);
            e.HasIndex(x => x.ReceivedUtc);
        });

        modelBuilder.Entity<EndpointInstanceEntity>(e =>
        {
            e.ToTable("EndpointInstances");
            e.HasKey(x => new { x.EndpointName, x.HostId });
            e.Property(x => x.ControlCommands).HasDefaultValue(true);
            e.Property(x => x.EndpointName).HasMaxLength(TimeoutFieldLimits.Name);
            IdColumn(e.Property(x => x.HostId), TimeoutFieldLimits.Id);
            e.HasIndex(x => x.LastReceivedUtc);
        });

        modelBuilder.Entity<LeaseEntity>(e =>
        {
            e.ToTable("Leases");
            e.HasKey(x => x.Name);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Owner).HasMaxLength(TimeoutFieldLimits.Id);
        });

        modelBuilder.Entity<ComponentStateEntity>(e =>
        {
            e.ToTable("ComponentState");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
        });
    }

    /// <summary>Keys and identifiers compare exactly, whatever the database collation is.</summary>
    protected virtual void IdColumn(PropertyBuilder property, int length) => property.HasMaxLength(length);

    protected abstract void ConfigureHistory(EntityTypeBuilder<TimeoutHistoryEntity> history);
}
