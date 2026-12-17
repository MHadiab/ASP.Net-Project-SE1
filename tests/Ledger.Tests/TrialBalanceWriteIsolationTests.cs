using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class TrialBalanceWriteIsolationTests : TestDatabase
{
    [Fact]
    public async Task Posting_commits_while_report_transaction_remains_open()
    {
        var issuance = Account(AccountType.SYSTEM);
        issuance.SystemCode = SystemAccountCode.CASH_ISSUANCE;
        issuance.AllowNegative = true;
        var source = Account(AccountType.CUSTOMER);
        var target = Account(AccountType.CUSTOMER);
        await using (var seed = CreateContext())
        {
            seed.LedgerAccounts.AddRange(issuance, source, target);
            await seed.SaveChangesAsync();
            var opening = Transfer(issuance.Id, source.Id, 100);
            opening.EntryType = JournalEntryType.OPENING_BALANCE;
            opening.ReferenceType = "MANUAL";
            await new PostingService(seed).PostAsync(opening);
        }

        var date = new DateOnly(2099, 12, 31);
        await using var reader = CreateContext();
        // Hold any transaction-scoped locks taken by the report until after posting.
        await using (var tx = await reader.Database.BeginTransactionAsync())
        {
            var before = await new TrialBalanceService(reader).GetAsync(date, CancellationToken.None);
            Assert.Equal(100L, before.Accounts.Single(a => a.AccountId == source.Id).Balance);
            Assert.Equal(0L, before.Accounts.Single(a => a.AccountId == target.Id).Balance);

            await using var writer = CreateContext();
            await writer.Database.OpenConnectionAsync();
            await writer.Database.ExecuteSqlRawAsync("SET lock_timeout = '5s'");
            await new PostingService(writer).PostAsync(Transfer(source.Id, target.Id, 40));

            await using var verify = CreateContext();
            var after = await new TrialBalanceService(verify).GetAsync(date, CancellationToken.None);
            Assert.True(after.IsBalanced);
            Assert.Equal(before.TotalDebit + 40L, after.TotalDebit);
            Assert.Equal(before.TotalCredit + 40L, after.TotalCredit);
            var books = await verify.AccountBalances.ToDictionaryAsync(b => b.AccountId, b => b.BookBalance);
            Assert.Equal(60L, books[source.Id]);
            Assert.Equal(40L, books[target.Id]);
            foreach (var id in new[] { source.Id, target.Id })
                Assert.Equal(books[id], after.Accounts.Single(a => a.AccountId == id).Balance);
            await tx.RollbackAsync();
        }
    }

    private static LedgerAccount Account(AccountType type)
    {
        var id = Guid.CreateVersion7();
        return new LedgerAccount { Id = id, AccountType = type, Balance = new AccountBalance { AccountId = id } };
    }

    private static JournalEntry Transfer(Guid from, Guid to, long amount) => new()
    {
        EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER",
        ReferenceId = Guid.CreateVersion7(), Description = "Report write isolation",
        CorrelationId = Guid.NewGuid().ToString(), CreatedBy = "Ledger.Tests",
        Lines = new List<JournalLine>
        {
            new() { AccountId = from, Direction = JournalDirection.DEBIT, Amount = amount },
            new() { AccountId = to, Direction = JournalDirection.CREDIT, Amount = amount }
        }
    };
}
