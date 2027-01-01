using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class TrialBalanceAggregationTests : TestDatabase
{
    [Fact]
    public async Task Runtime_role_can_insert_lines_but_cannot_modify_summary_directly()
    {
        await using var db = CreateContext();
        var source = Guid.NewGuid();
        var target = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount { Id = source, AccountType = AccountType.CUSTOMER },
            new LedgerAccount { Id = target, AccountType = AccountType.CUSTOMER });
        var entry = new JournalEntry { EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
            ReferenceId = Guid.NewGuid(), TotalAmount = 30, BusinessDate = new DateOnly(2026, 12, 17),
            CorrelationId = "permissions-test", CreatedBy = "test" };
        db.JournalEntries.Add(entry);
        await db.SaveChangesAsync();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE ROLE trial_runtime;
            GRANT USAGE ON SCHEMA public TO trial_runtime;
            GRANT INSERT ON journal_lines TO trial_runtime;
            GRANT SELECT ON daily_trial_balance TO trial_runtime;
            SET ROLE trial_runtime;
            """);
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO journal_lines (id, entry_id, line_no, account_id, direction, amount, balance_after, posted_at)
            VALUES ({Guid.NewGuid()}, {entry.Id}, 1, {source}, 'DEBIT', 30, -30, {now}),
                   ({Guid.NewGuid()}, {entry.Id}, 2, {target}, 'CREDIT', 30, 30, {now})
            """);
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("UPDATE daily_trial_balance SET debit = 0"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        await db.Database.ExecuteSqlRawAsync("RESET ROLE");
        var report = await new TrialBalanceService(db).GetAsync(new DateOnly(2026, 12, 17), CancellationToken.None);
        Assert.Equal(30, report.Accounts.Single(account => account.AccountId == source).TotalDebit);
        Assert.Equal(30, report.Accounts.Single(account => account.AccountId == target).TotalCredit);
    }

    [Fact]
    public async Task Rolled_back_posting_does_not_change_daily_totals()
    {
        await using var db = CreateContext();
        var source = Guid.NewGuid();
        var target = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount { Id = source, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = source, BookBalance = 100 } },
            new LedgerAccount { Id = target, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = target } });
        await db.SaveChangesAsync();
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await new PostingService(db).PostAsync(new JournalEntry
            {
                EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER",
                ReferenceId = Guid.NewGuid(), CorrelationId = "rollback-test", CreatedBy = "test",
                Lines = [new JournalLine { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 30 },
                    new JournalLine { AccountId = target, Direction = JournalDirection.CREDIT, Amount = 30 }]
            });
            var inside = await new TrialBalanceService(db).GetAsync(new DateOnly(9999, 12, 31), CancellationToken.None);
            Assert.Equal(30, inside.Accounts.Single(account => account.AccountId == source).TotalDebit);
            await transaction.RollbackAsync();
        }
        await using var verify = CreateContext();
        var report = await new TrialBalanceService(verify).GetAsync(new DateOnly(9999, 12, 31), CancellationToken.None);
        Assert.Equal(0, report.Accounts.Single(account => account.AccountId == source).TotalDebit);
        Assert.Equal(0, report.Accounts.Single(account => account.AccountId == target).TotalCredit);
    }
}
