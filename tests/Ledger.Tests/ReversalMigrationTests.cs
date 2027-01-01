using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class ReversalMigrationTests : TestDatabase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fresh_and_upgraded_databases_preserve_original_data_and_support_reversal(bool upgrade)
    {
        await using var db = CreateContext();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount { Id = source, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = source, BookBalance = 100 } },
            new LedgerAccount { Id = destination, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = destination } });
        await db.SaveChangesAsync();
        var original = await new PostingService(db).PostAsync(new JournalEntry
        {
            EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER", ReferenceId = Guid.NewGuid(),
            Description = "Before upgrade", CorrelationId = "migration-test", CreatedBy = "Ledger.Tests",
            Lines = [new JournalLine { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 80 },
                new JournalLine { AccountId = destination, Direction = JournalDirection.CREDIT, Amount = 80 }]
        });
        db.ChangeTracker.Clear();
        if (upgrade)
        {
            await db.GetService<IMigrator>().MigrateAsync("20261212120000_EnforceJournalImmutability");
            Assert.False(await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS(SELECT 1 FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'journal_entries' AND column_name = 'reversal_case_id') AS "Value"
                """).SingleAsync());
            await db.Database.MigrateAsync();
        }
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        var prior = await new TrialBalanceService(db).GetAsync(new DateOnly(9999, 12, 31), CancellationToken.None);
        Assert.Equal(80, prior.Accounts.Single(account => account.AccountId == source).TotalDebit);
        Assert.Equal(80, prior.Accounts.Single(account => account.AccountId == destination).TotalCredit);
        var reversed = await new ReverseService(db, new PostingService(db)).ReverseAsync(original.Id,
            new ReverseEntryRequest("Migration verified", "CSTAR-2-upgrade"), "migration-test", CancellationToken.None);
        Assert.Equal("CSTAR-2-upgrade", reversed.CaseId);
        Assert.Equal(original.Id, reversed.ReversesEntryId);
        var persisted = await db.JournalEntries.AsNoTracking().Include(entry => entry.Lines).SingleAsync(entry => entry.Id == original.Id);
        Assert.Equal(original.Description, persisted.Description);
        Assert.Equal(original.PostedAt, persisted.PostedAt);
        Assert.Equal(original.EntryNumber, persisted.EntryNumber);
        Assert.Null(persisted.ReversalCaseId);
        Assert.Equal(original.Lines.OrderBy(line => line.LineNo).Select(line => (line.Id, line.Direction, line.Amount, line.BalanceAfter)),
            persisted.Lines.OrderBy(line => line.LineNo).Select(line => (line.Id, line.Direction, line.Amount, line.BalanceAfter)));
        Assert.Equal(100, (await db.AccountBalances.AsNoTracking().SingleAsync(balance => balance.AccountId == source)).BookBalance);
        Assert.Equal(0, (await db.AccountBalances.AsNoTracking().SingleAsync(balance => balance.AccountId == destination)).BookBalance);
        var after = await new TrialBalanceService(db).GetAsync(new DateOnly(9999, 12, 31), CancellationToken.None);
        Assert.Equal(80, after.Accounts.Single(account => account.AccountId == source).TotalCredit);
        Assert.Equal(80, after.Accounts.Single(account => account.AccountId == destination).TotalDebit);
    }
}
