using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Errors;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger_and_Inventory_Service.Services;

public class TrialBalanceService(AppDbContext db)
{
    public async Task<TrialBalanceResponse> GetAsync(DateOnly date, CancellationToken ct)
    {
        // Keep all account rows and both totals on the same PostgreSQL statement snapshot.
        var movements = db.JournalLines.Where(l => l.Entry.BusinessDate <= date)
            .GroupBy(l => l.AccountId)
            .Select(g => new
            {
                Id = g.Key,
                Debit = g.Sum(l => l.Direction == JournalDirection.DEBIT ? l.Amount : 0L),
                Credit = g.Sum(l => l.Direction == JournalDirection.CREDIT ? l.Amount : 0L)
            });
        var query = from a in db.LedgerAccounts
                    join m in movements on a.Id equals m.Id into totals
                    from t in totals.DefaultIfEmpty()
                    orderby a.Id
                    select new { a.Id, a.AccountType, Debit = (long?)t.Debit ?? 0L,
                        Credit = (long?)t.Credit ?? 0L };
        try
        {
            var rows = await query.ToListAsync(ct);
            // PostingService increases book balance on credit for both account types.
            var accounts = rows.Select(r => new TrialBalanceAccount(r.Id, r.AccountType.ToString(),
                r.Debit, r.Credit, checked(r.Credit - r.Debit))).ToArray();
            return TrialBalanceResponse.FromAccounts(date, accounts);
        }
        catch (Exception error) when (error is NpgsqlException { IsTransient: true }
            or InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } })
        {
            throw new AppException("SERVICE_UNAVAILABLE", 503, "Database unavailable",
                "Trial balance cannot be retrieved right now.");
        }
    }
}
