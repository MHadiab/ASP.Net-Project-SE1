using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ledger_and_Inventory_Service.Data.Configurations;

public class AccountPermissionAuditConfiguration : IEntityTypeConfiguration<AccountPermissionAudit>
{
    public void Configure(EntityTypeBuilder<AccountPermissionAudit> builder)
    {
        builder.ToTable("account_permission_audit");
        builder.HasKey(row => row.Id);
        builder.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(row => row.AccountId).HasColumnName("account_id");
        builder.Property(row => row.OldAllowed).HasColumnName("old_allowed");
        builder.Property(row => row.NewAllowed).HasColumnName("new_allowed");
        builder.Property(row => row.OldReason).HasColumnName("old_reason").HasMaxLength(200);
        builder.Property(row => row.NewReason).HasColumnName("new_reason").HasMaxLength(200);
        builder.Property(row => row.Source).HasColumnName("source").HasMaxLength(32);
        builder.Property(row => row.Actor).HasColumnName("actor").HasMaxLength(128);
        builder.Property(row => row.CorrelationId).HasColumnName("correlation_id").HasMaxLength(64);
        builder.Property(row => row.OccurredAt).HasColumnName("occurred_at");
        builder.HasOne<LedgerAccount>().WithMany().HasForeignKey(row => row.AccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(row => new { row.AccountId, row.OccurredAt });
    }
}
