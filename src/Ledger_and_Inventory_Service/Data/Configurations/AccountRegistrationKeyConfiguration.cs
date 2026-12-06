using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ledger_and_Inventory_Service.Data.Configurations;

public class AccountRegistrationKeyConfiguration
    : IEntityTypeConfiguration<AccountRegistrationKey>
{
    public void Configure(EntityTypeBuilder<AccountRegistrationKey> builder)
    {
        builder.ToTable("account_registration_keys");
        builder.HasKey(x => x.Key);
        builder.Property(x => x.Key).HasColumnName("key").HasMaxLength(128);
        builder.Property(x => x.RequestHash).HasColumnName("request_hash")
            .HasMaxLength(64).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at")
            .HasColumnType("timestamp with time zone");
    }
}