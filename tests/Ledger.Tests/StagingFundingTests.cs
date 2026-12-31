using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

public class StagingFundingTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    [Fact]
    public async Task Funding_posts_balanced_entry_once_and_rejects_changed_retry()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var accountId = Guid.NewGuid();
        db.LedgerAccounts.Add(new LedgerAccount
        {
            Id = accountId, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = accountId }
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = scope.ServiceProvider.GetRequiredService<StagingFundingService>();
        var request = new StagingFundingRequest(accountId, 2500000, Guid.NewGuid());

        var first = await service.FundAsync(request);
        var replay = await service.FundAsync(request);
        var conflict = await Assert.ThrowsAsync<AppException>(() => service.FundAsync(request with { Amount = 1 }));

        Assert.Equal(first, replay);
        Assert.Equal("IDEMPOTENCY_KEY_REUSED", conflict.Code);
        db.ChangeTracker.Clear();
        var entry = await db.JournalEntries.Include(row => row.Lines).SingleAsync(row => row.Id == first.EntryId);
        Assert.Equal(JournalEntryType.OPENING_BALANCE, entry.EntryType);
        Assert.Equal(2500000, entry.Lines.Single(line => line.Direction == JournalDirection.CREDIT).Amount);
        Assert.Equal(2500000, entry.Lines.Single(line => line.Direction == JournalDirection.DEBIT).Amount);
        Assert.Equal(2500000, (await db.AccountBalances.FindAsync(accountId))!.BookBalance);
        Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.ReferenceId == request.OperationId));
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(row => row.AggregateId == first.EntryId));
    }

    [Fact]
    public async Task Unknown_customer_does_not_create_a_receipt_or_journal()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<StagingFundingService>();
        var request = new StagingFundingRequest(Guid.NewGuid(), 100, Guid.NewGuid());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.FundAsync(request));
        Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == request.OperationId.ToString()));
        Assert.False(await db.JournalEntries.AnyAsync(row => row.ReferenceId == request.OperationId));
    }
}
