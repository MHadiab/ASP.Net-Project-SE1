using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.Services;

public class HoldExpiryService(AppDbContext db, ILogger<HoldExpiryService> log) : IHoldExpiryService
{
    public async Task<int> ExpireBatchAsync(int batchSize, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;

        var candidates = await db.Holds.AsNoTracking()
            .Where(h => h.Status == HoldStatus.Active && h.ExpiresAt <= now)
            .OrderBy(h => h.ExpiresAt)
            .Take(batchSize)
            .Select(h => new { h.Id, h.AccountId })
            .ToListAsync(ct);
        var expired = 0;
        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await ExpireOneAsync(c.Id, c.AccountId, ct)) expired++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // خرابی یه Hold نباید بقیه رو متوقف کنه
                log.LogError(ex, "Failed to expire hold {HoldId}", c.Id);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
        return expired;
    }
    
    private async Task<bool> ExpireOneAsync(Guid holdId, Guid accountId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // ۲) قفل موجودی؛ اگه جای دیگه قفل بود، رد می‌شیم (SKIP LOCKED)
        var balance = await db.AccountBalances
            .FromSqlInterpolated($"""
                                  SELECT * FROM account_balances
                                  WHERE account_id = {accountId}
                                  FOR UPDATE SKIP LOCKED
                                  """)
            .SingleOrDefaultAsync(ct);

        if (balance is null) return false;  // دور بعد دوباره امتحان می‌شه

        // ۳) بعد از قفل، وضعیت رو دوباره چک می‌کنیم
        var now = DateTimeOffset.UtcNow;
        var hold = await db.Holds.SingleAsync(h => h.Id == holdId, ct);
        await db.Entry(balance).ReloadAsync(ct);
        await db.Entry(hold).ReloadAsync(ct);
        if (hold.Status != HoldStatus.Active || hold.ExpiresAt > now)
            return false;                            // قبلاً Release/Capture/Expire شده

        // ۴) ACTIVE → EXPIRED
        hold.Status = HoldStatus.Expired;
        hold.ResolvedAt = now;
        hold.ReleaseReason = "expired";

        balance.HeldAmount -= hold.Amount;
        balance.Version++;
        balance.UpdatedAt = now;

        if (balance.HeldAmount < 0)
            throw new InvalidOperationException("held_amount became negative.");

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        log.LogInformation("Hold {HoldId} expired", holdId);
        return true;
    } 
}
