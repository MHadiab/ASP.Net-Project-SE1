using System;
using System.Threading;
using System.Threading.Tasks;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.Data;

// Creates the two system accounts (US-1) if they do not exist yet.
// Only system accounts may have a negative balance, so the whole ledger always sums to zero.
public static class SystemAccountSeed
{
    public static readonly Guid ClearingAccountId = Guid.Parse("0192a7d0-0000-7000-8000-000000000010");

    public static async Task EnsureAsync(
        AppDbContext db,
        CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(437913021451)", ct);

        foreach (var code in Enum.GetValues<SystemAccountCode>())
        {
            var exists = await db.LedgerAccounts
                .AnyAsync(a => a.SystemCode == code, ct);

            if (exists) continue;

            var id = code == SystemAccountCode.CLEARING ? ClearingAccountId : Guid.CreateVersion7();
            var now = DateTimeOffset.UtcNow;

            db.LedgerAccounts.Add(new LedgerAccount
            {
                Id = id,
                AccountType = AccountType.SYSTEM,
                SystemCode = code,
                AllowNegative = true,
                CreatedAt = now,
                UpdatedAt = now,
                Balance = new AccountBalance { AccountId = id, UpdatedAt = now }
            });
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}
