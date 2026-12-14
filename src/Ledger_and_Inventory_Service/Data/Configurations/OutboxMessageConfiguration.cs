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
        builder.HasIndex(message => message.AggregateId).IsUnique();
        builder.HasIndex(message => new { message.CreatedAt, message.EventId })
            .HasFilter("published_at IS NULL");
    }
}
