using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ledger_and_Inventory_Service.Data.Configurations;

public class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("outbox");
        builder.HasKey(message => message.EventId);
        builder.Property(message => message.EventId).HasColumnName("event_id").ValueGeneratedNever();
        builder.Property(message => message.AggregateId).HasColumnName("aggregate_id");
        builder.Property(message => message.RoutingKey).HasColumnName("routing_key").HasMaxLength(128);
        builder.Property(message => message.Payload).HasColumnName("payload").HasColumnType("jsonb");
        builder.Property(message => message.CreatedAt).HasColumnName("created_at");
        builder.Property(message => message.PublishedAt).HasColumnName("published_at");
        builder.Property(message => message.AttemptCount).HasColumnName("attempt_count");
        builder.Property(message => message.NextAttemptAt).HasColumnName("next_attempt_at");
        builder.Property(message => message.LeaseUntil).HasColumnName("lease_until");
        builder.Property(message => message.LeaseId).HasColumnName("lease_id");
        builder.Property(message => message.QuarantinedAt).HasColumnName("quarantined_at");
        builder.Property(message => message.LastError).HasColumnName("last_error").HasMaxLength(256);
        builder.HasIndex(message => message.AggregateId).IsUnique();
        builder.HasIndex(message => new { message.CreatedAt, message.EventId })
            .HasFilter("published_at IS NULL");
    }
}
