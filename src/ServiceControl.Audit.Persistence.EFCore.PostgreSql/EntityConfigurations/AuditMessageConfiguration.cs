namespace ServiceControl.Audit.Persistence.EFCore.PostgreSql.EntityConfigurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ServiceControl.Audit.Persistence.EFCore.Entities;

class AuditMessageConfiguration : IEntityTypeConfiguration<AuditMessageEntity>
{
    public void Configure(EntityTypeBuilder<AuditMessageEntity> builder)
    {
        // The message lists hide system messages by default, so without IsSystemMessage here their counts read every row. The per-day audit count also reads ProcessedAt.
        builder.HasIndex(e => e.TimeSent).IncludeProperties(e => e.IsSystemMessage);
        builder.HasIndex(e => new { e.ReceivingEndpointName, e.TimeSent }).IncludeProperties(e => new { e.IsSystemMessage, e.ProcessedAt });
    }
}
