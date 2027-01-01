using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using Xunit;

namespace Ledger.Tests;

public class LedgerAccountAndBalanceServiceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres =
        new PostgreSqlBuilder("postgres:17").Build();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    private AppDbContext CreateContext() => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_postgres.GetConnectionString()).Options);

    private static LedgerAccountService AccountService(AppDbContext db) =>
        new(db, NullLogger<LedgerAccountService>.Instance);

    private static CreateLedgerAccountRequest NewRequest(Guid? id = null) =>
        new(id ?? Guid.CreateVersion7(), "CUSTOMER", "IRR");

    // ---------------- LedgerAccountService ----------------

    [Fact]
    public async Task Create_makes_account_and_zero_balance_row()
    {
        var request = NewRequest();

        await using (var db = CreateContext())
        {
            var response = await AccountService(db).CreateAsync(request, default);

            Assert.Equal(request.AccountId, response.AccountId);
            Assert.Equal("CUSTOMER", response.AccountType);
            Assert.Equal("IRR", response.Currency);
            Assert.True(response.PostingAllowed);
        }

        await using var verify = CreateContext();
        var balance = await verify.AccountBalances
            .SingleAsync(b => b.AccountId == request.AccountId);
        Assert.Equal(0, balance.BookBalance);
        Assert.Equal(0, balance.HeldAmount);
    }

    [Fact]
    public async Task Create_twice_with_same_body_returns_same_account()
    {
        var request = NewRequest();

        await using var first = CreateContext();
        var a = await AccountService(first).CreateAsync(request, default);

        await using var second = CreateContext();
        var b = await AccountService(second).CreateAsync(request, default);

        Assert.Equal(a.AccountId, b.AccountId);
        Assert.Equal(a.CreatedAt, b.CreatedAt, TimeSpan.FromMilliseconds(1));
        await using var verify = CreateContext();
        Assert.Equal(1, await verify.LedgerAccounts
            .CountAsync(x => x.Id == request.AccountId));
    }

    [Fact]
    public async Task Create_with_same_id_but_different_account_type_is_conflict()
    {
        var id = Guid.CreateVersion7();

        await using (var db = CreateContext())
        {
            db.LedgerAccounts.Add(new LedgerAccount
            {
                Id = id,
                AccountType = AccountType.SYSTEM,
                SystemCode = SystemAccountCode.CLEARING,
                AllowNegative = true,
                Balance = new AccountBalance { AccountId = id }
            });
            await db.SaveChangesAsync();
        }

        await using var service = CreateContext();
        var ex = await Assert.ThrowsAsync<AppException>(() =>
            AccountService(service).CreateAsync(NewRequest(id), default));

        Assert.Equal("CONFLICT", ex.Code);
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task Get_returns_account()
    {
        var request = NewRequest();
        await using (var db = CreateContext())
            await AccountService(db).CreateAsync(request, default);

        await using var read = CreateContext();
        var response = await AccountService(read).GetAsync(request.AccountId, default);

        Assert.Equal(request.AccountId, response.AccountId);
        Assert.True(response.PostingAllowed);
    }

    [Fact]
    public async Task Get_unknown_account_throws_not_found()
    {
        await using var db = CreateContext();

        var ex = await Assert.ThrowsAsync<AppException>(() =>
            AccountService(db).GetAsync(Guid.CreateVersion7(), default));

        Assert.Equal("NOT_FOUND", ex.Code);
        Assert.Equal(404, ex.Status);
    }

    [Fact]
    public async Task SetPermission_false_then_true_updates_flag_and_reason()
    {
        var request = NewRequest();
        await using (var db = CreateContext())
            await AccountService(db).CreateAsync(request, default);

        await using (var db = CreateContext())
        {
            var blocked = await AccountService(db).SetPermissionAsync(
                request.AccountId,
                new UpdateAccountPermissionRequest(false, "  frozen by S1  "),
                default);

            Assert.False(blocked.PostingAllowed);
        }

        await using (var verify = CreateContext())
        {
            var row = await verify.LedgerAccounts.AsNoTracking()
                .SingleAsync(a => a.Id == request.AccountId);
            Assert.False(row.PostingAllowed);
            Assert.Equal("frozen by S1", row.Reason);
        }

        await using (var db = CreateContext())
        {
            var open = await AccountService(db).SetPermissionAsync(
                request.AccountId,
                new UpdateAccountPermissionRequest(true, null),
                default);

            Assert.True(open.PostingAllowed);
        }

        await using var verify2 = CreateContext();
        var reopened = await verify2.LedgerAccounts.AsNoTracking()
            .SingleAsync(a => a.Id == request.AccountId);
        Assert.Null(reopened.Reason);
    }

    [Fact]
    public async Task SetPermission_unknown_account_throws_not_found()
    {
        await using var db = CreateContext();

        var ex = await Assert.ThrowsAsync<AppException>(() =>
            AccountService(db).SetPermissionAsync(
                Guid.CreateVersion7(),
                new UpdateAccountPermissionRequest(false, null),
                default));

        Assert.Equal("NOT_FOUND", ex.Code);
    }

    [Fact]
    public async Task SystemAccountSeed_creates_both_accounts_once()
    {
        await using (var db = CreateContext())
            await SystemAccountSeed.EnsureAsync(db);
        await using (var db = CreateContext())
            await SystemAccountSeed.EnsureAsync(db);

        await using var verify = CreateContext();
        var system = await verify.LedgerAccounts.AsNoTracking()
            .Where(a => a.AccountType == AccountType.SYSTEM)
            .ToListAsync();

        Assert.Equal(2, system.Count);
        Assert.Contains(system, a => a.SystemCode == SystemAccountCode.CLEARING);
        Assert.Contains(system, a => a.SystemCode == SystemAccountCode.CLEARING && a.Id == SystemAccountSeed.ClearingAccountId);
        Assert.Contains(system, a => a.SystemCode == SystemAccountCode.CASH_ISSUANCE);
        Assert.All(system, a => Assert.True(a.AllowNegative));
    }

    [Fact]
    public async Task SystemAccountSeed_preserves_existing_clearing_account()
    {
        var existingId = Guid.CreateVersion7();
        await using (var db = CreateContext())
        {
            db.LedgerAccounts.Add(new LedgerAccount
            {
                Id = existingId, AccountType = AccountType.SYSTEM,
                SystemCode = SystemAccountCode.CLEARING, AllowNegative = true,
                Balance = new AccountBalance { AccountId = existingId }
            });
            await db.SaveChangesAsync();
        }

        await using (var db = CreateContext())
            await SystemAccountSeed.EnsureAsync(db);

        await using var verify = CreateContext();
        Assert.Equal(existingId, await verify.LedgerAccounts
            .Where(account => account.SystemCode == SystemAccountCode.CLEARING)
            .Select(account => account.Id).SingleAsync());
    }

    [Fact]
    public async Task SystemAccountSeed_handles_concurrent_startups()
    {
        async Task SeedAsync()
        {
            await using var db = CreateContext();
            await SystemAccountSeed.EnsureAsync(db);
        }

        await Task.WhenAll(SeedAsync(), SeedAsync());
        await using var verify = CreateContext();
        Assert.Equal(2, await verify.LedgerAccounts.CountAsync(account => account.AccountType == AccountType.SYSTEM));
        Assert.Equal(2, await verify.AccountBalances.CountAsync());
    }

    // ---------------- BalanceService ----------------

    [Fact]
    public async Task Balance_of_new_account_is_zero()
    {
        var request = NewRequest();
        await using (var db = CreateContext())
            await AccountService(db).CreateAsync(request, default);

        await using var read = CreateContext();
        var balance = await new BalanceService(read)
            .GetBalanceAsync(request.AccountId, default);

        Assert.Equal(0, balance.Book.Amount);
        Assert.Equal(0, balance.Held.Amount);
        Assert.Equal(0, balance.Available.Amount);
        Assert.Equal("IRR", balance.Book.Currency);
    }

    [Fact]
    public async Task Balance_available_is_book_minus_held()
    {
        var request = NewRequest();
        await using (var db = CreateContext())
            await AccountService(db).CreateAsync(request, default);

        await using (var db = CreateContext())
        {
            var row = await db.AccountBalances
                .SingleAsync(b => b.AccountId == request.AccountId);
            row.BookBalance = 10_000_000;
            row.HeldAmount = 2_500_000;
            await db.SaveChangesAsync();
        }

        await using var read = CreateContext();
        var balance = await new BalanceService(read)
            .GetBalanceAsync(request.AccountId, default);

        Assert.Equal(10_000_000, balance.Book.Amount);
        Assert.Equal(2_500_000, balance.Held.Amount);
        Assert.Equal(7_500_000, balance.Available.Amount);
        Assert.Equal(request.AccountId, balance.AccountId);
    }

    [Fact]
    public async Task Balance_stays_readable_when_posting_is_blocked()
    {
        var request = NewRequest();
        await using (var db = CreateContext())
            await AccountService(db).CreateAsync(request, default);
        await using (var db = CreateContext())
            await AccountService(db).SetPermissionAsync(
                request.AccountId,
                new UpdateAccountPermissionRequest(false, "frozen"),
                default);

        await using var read = CreateContext();
        var balance = await new BalanceService(read)
            .GetBalanceAsync(request.AccountId, default);

        Assert.Equal(0, balance.Available.Amount);
    }

    [Fact]
    public async Task Balance_of_unknown_account_throws_not_found()
    {
        await using var db = CreateContext();

        var ex = await Assert.ThrowsAsync<AppException>(() =>
            new BalanceService(db).GetBalanceAsync(Guid.CreateVersion7(), default));

        Assert.Equal("NOT_FOUND", ex.Code);
        Assert.Equal(404, ex.Status);
    }
}
