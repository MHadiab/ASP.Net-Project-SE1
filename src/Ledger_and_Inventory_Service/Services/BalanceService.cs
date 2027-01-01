using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.Services;

public class BalanceService(AppDbContext db) : IBalanceService
{
    public async Task<BalanceResponse> GetBalanceAsync(
        Guid accountId,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var row = await db.AccountBalances
                      .AsNoTracking()
                      .Where(b => b.AccountId == accountId)
                      .Select(b => new
                      {
                          b.BookBalance,
                          b.HeldAmount,
                          ExpiredAmount = db.Holds.Where(hold => hold.AccountId == b.AccountId
                              && hold.Status == HoldStatus.Active && hold.ExpiresAt <= now)
                              .Sum(hold => (long?)hold.Amount) ?? 0,
                          b.Account.Currency
                      })
                      .FirstOrDefaultAsync(ct)
                  ?? throw new AppException(
                      "NOT_FOUND",
                      404,
                      "Ledger account not found",
                      $"No ledger account exists for {accountId}.");

        var currency = row.Currency.Trim();

        return new BalanceResponse(
            accountId,
            new MoneyDto(row.BookBalance, currency),
            new MoneyDto(row.HeldAmount - row.ExpiredAmount, currency),
            new MoneyDto(row.BookBalance - (row.HeldAmount - row.ExpiredAmount), currency),
            now);
    }
}
