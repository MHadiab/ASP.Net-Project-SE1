using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Errors;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger_and_Inventory_Service.Services;

public class TrialBalanceService(AppDbContext db)
{
    public async Task<TrialBalanceResponse> GetAsync(DateOnly date, CancellationToken ct)
    {
        try
        {
            var rows = await db.Database.SqlQuery<TrialBalanceRow>($"""
                SELECT account.id AS "Id", account.account_type AS "AccountType",
                    COALESCE(movement.debit, 0)::bigint AS "Debit",
                    COALESCE(movement.credit, 0)::bigint AS "Credit"
                FROM ledger_accounts AS account
                LEFT JOIN (
                    SELECT account_id, SUM(debit) AS debit, SUM(credit) AS credit
                    FROM daily_trial_balance WHERE business_date <= {date}
                    GROUP BY account_id
                ) AS movement ON movement.account_id = account.id
                ORDER BY account.id
                """).ToListAsync(ct);
            var accounts = rows.Select(r => new TrialBalanceAccount(r.Id, r.AccountType,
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

    private sealed class TrialBalanceRow
    {
        public Guid Id { get; set; }
        public string AccountType { get; set; } = "";
        public long Debit { get; set; }
        public long Credit { get; set; }
    }
}
