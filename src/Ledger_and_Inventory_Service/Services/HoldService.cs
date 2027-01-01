using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Ledger_and_Inventory_Service.Services;

public class HoldService(AppDbContext db, ILogger<HoldService> logger) : IHoldService
{
    public async Task<HoldResponse> CreateHoldAsync(CreateHoldRequest request,
        string correlationId, string? idempotencyKey, CancellationToken ct)
    {
        if (request.Amount is null || request.Amount.Amount <= 0)
            throw new AppException("ERROR_VALIDATION", 400, "Hold amount must be positive.");
        await using var owned = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var transaction = db.Database.CurrentTransaction!;
        try
        {
            var account = await db.LedgerAccounts.FromSqlInterpolated($"""
                SELECT a.*, a.xmin FROM ledger_accounts AS a
                WHERE a.id = {request.AccountId} FOR SHARE
                """).AsNoTracking().SingleOrDefaultAsync(ct)
                ?? throw new AppException("NOT_FOUND", 404, "Account not found");
            var balance = await LockBalanceAsync(request.AccountId, ct);
            var existing = await db.Holds.AsNoTracking().SingleOrDefaultAsync(
                hold => hold.ReferenceType == "TRANSFER" && hold.ReferenceId == request.TransferId, ct);
            if (existing is not null)
            {
                if (existing.AccountId != request.AccountId || existing.Amount != request.Amount.Amount
                    || existing.Currency != request.Amount.Currency)
                    throw new AppException("CONFLICT", 409, "Transfer already has a hold with different parameters");
                if (owned is not null) await owned.CommitAsync(ct);
                return MapToResponse(existing, DateTimeOffset.UtcNow);
            }
            if (!account.PostingAllowed)
                throw new AppException("ACCOUNT_BLOCKED", 422, "Account is blocked");
            if (account.Currency != request.Amount.Currency)
                throw new AppException("CURRENCY_MISMATCH", 400, "Currency mismatch");
            var now = DateTimeOffset.UtcNow;
            var expiredAmount = await db.Holds.AsNoTracking()
                .Where(hold => hold.AccountId == request.AccountId && hold.Status == HoldStatus.Active && hold.ExpiresAt <= now)
                .SumAsync(hold => (long?)hold.Amount, ct) ?? 0;
            if (balance is null || checked(balance.BookBalance - (balance.HeldAmount - expiredAmount)) < request.Amount.Amount)
                throw new AppException("INSUFFICIENT_FUNDS", 422, "Insufficient available funds");
            var hold = new Hold
            {
                AccountId = request.AccountId, Amount = request.Amount.Amount,
                Currency = request.Amount.Currency, ReferenceType = "TRANSFER", ReferenceId = request.TransferId,
                ExpiresAt = now.AddSeconds(request.ExpiresInSeconds ?? 900), CreatedAt = now,
                CorrelationId = correlationId
            };
            balance.HeldAmount = checked(balance.HeldAmount + hold.Amount);
            balance.Version = checked(balance.Version + 1);
            balance.UpdatedAt = now;
            db.Holds.Add(hold);
            await db.SaveChangesAsync(ct);
            if (owned is not null) await owned.CommitAsync(ct);
            logger.LogInformation("Hold {HoldId} created for account {AccountId}", hold.Id, hold.AccountId);
            return MapToResponse(hold);
        }
        catch (Exception error)
        {
            if (transaction.GetDbTransaction().Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            if (error is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } })
                throw new AppException("CONFLICT", 409, "Transfer already has a hold");
            throw;
        }
    }

    public async Task<HoldResponse> GetHoldByIdAsync(Guid holdId, CancellationToken ct)
    {
        var hold = await db.Holds.AsNoTracking().SingleOrDefaultAsync(row => row.Id == holdId, ct)
            ?? throw new AppException("NOT_FOUND", 404, "Hold not found");
        return MapToResponse(hold, DateTimeOffset.UtcNow);
    }

    public async Task<HoldResponse> ReleaseHoldAsync(Guid holdId, ReleaseHoldRequest? request,
        string correlationId, CancellationToken ct)
    {
        var accountId = await db.Holds.AsNoTracking().Where(hold => hold.Id == holdId)
            .Select(hold => (Guid?)hold.AccountId).SingleOrDefaultAsync(ct)
            ?? throw new AppException("HOLD_NOT_FOUND", 404, "Hold not found");
        await using var owned = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var transaction = db.Database.CurrentTransaction!;
        try
        {
            var balance = await LockBalanceAsync(accountId, ct)
                ?? throw new AppException("CONFLICT", 409, "Hold has no account balance");
            var hold = await db.Holds.FromSqlInterpolated($"""
                SELECT h.*, h.xmin FROM holds AS h WHERE h.id = {holdId} FOR UPDATE
                """).AsTracking().SingleAsync(ct);
            await db.Entry(hold).ReloadAsync(ct);
            if (hold.Status == HoldStatus.Captured)
                throw new AppException("HOLD_ALREADY_CAPTURED", 409, "A captured hold cannot be released");
            if (hold.Status == HoldStatus.Active)
            {
                var now = DateTimeOffset.UtcNow;
                if (hold.ExpiresAt <= now)
                {
                    hold.Status = HoldStatus.Expired;
                    hold.ResolvedAt = now;
                    hold.ReleaseReason = "expired";
                }
                else hold.Release(request?.Reason);
                balance.HeldAmount = checked(balance.HeldAmount - hold.Amount);
                balance.Version = checked(balance.Version + 1);
                balance.UpdatedAt = DateTimeOffset.UtcNow;
                if (balance.HeldAmount < 0)
                    throw new AppException("CONFLICT", 409, "Hold reservation is inconsistent");
                await db.SaveChangesAsync(ct);
            }
            if (owned is not null) await owned.CommitAsync(ct);
            logger.LogInformation("Hold {HoldId} release completed. correlation_id={CorrelationId}", holdId, correlationId);
            return MapToResponse(hold);
        }
        catch
        {
            if (transaction.GetDbTransaction().Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<AccountBalance?> LockBalanceAsync(Guid accountId, CancellationToken ct)
    {
        var balance = await db.AccountBalances.FromSqlInterpolated($"""
            SELECT * FROM account_balances WHERE account_id = {accountId} FOR UPDATE
            """).AsTracking().SingleOrDefaultAsync(ct);
        if (balance is not null) await db.Entry(balance).ReloadAsync(ct);
        return balance;
    }

    internal static HoldResponse MapToResponse(Hold hold, DateTimeOffset? effectiveAt = null) => new(
        hold.Id, hold.AccountId, new MoneyDto(hold.Amount, hold.Currency),
        (effectiveAt.HasValue && hold.Status == HoldStatus.Active && hold.ExpiresAt <= effectiveAt.Value
            ? HoldStatus.Expired : hold.Status).ToString().ToUpperInvariant(), hold.ReferenceId, hold.ExpiresAt,
        hold.CapturedEntryId, hold.CreatedAt, hold.ResolvedAt);
}
