using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ledger_and_Inventory_Service.Data.Configurations;

public class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("idempotency_keys");
        builder.HasKey(record => new { record.Operation, record.Key });
        builder.Property(record => record.Operation).HasColumnName("operation").HasMaxLength(64);
        builder.Property(record => record.Key).HasColumnName("key").HasMaxLength(128);
        builder.Property(record => record.RequestHash).HasColumnName("request_hash").HasMaxLength(64);
        builder.Property(record => record.ResponseJson).HasColumnName("response_json");
        builder.Property(record => record.StatusCode).HasColumnName("status_code");
        builder.Property(record => record.CreatedAt).HasColumnName("created_at");
        builder.Property(record => record.RetainUntil).HasColumnName("retain_until");
    }
}
