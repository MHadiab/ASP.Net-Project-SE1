using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

public class HoldExpiryTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // یک حساب با موجودی ۱۰۰۰ و چند Hold؛ held_amount = جمع Holdهای Active
    private async Task<(Guid Account, List<Guid> Holds)> SeedAsync(
        params (long Amount, bool Overdue, HoldStatus Status)[] holds)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = Guid.NewGuid();
        var entities = holds.Select(h => new Hold
        {
            AccountId = account, Amount = h.Amount, Status = h.Status,
            ReferenceId = Guid.NewGuid(), CorrelationId = "expiry-test",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(h.Overdue ? -5 : 15)
        }).ToList();
        db.LedgerAccounts.Add(new LedgerAccount
        {
            Id = account, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance
            {
                AccountId = account, BookBalance = 1000,
                HeldAmount = holds.Where(h => h.Status == HoldStatus.Active).Sum(h => h.Amount)
            }
        });
        db.Holds.AddRange(entities);
        await db.SaveChangesAsync();
        return (account, entities.Select(h => h.Id).ToList());
    }

    private async Task<int> ExpireAsync(int batchSize = 1000)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IHoldExpiryService>()
            .ExpireBatchAsync(batchSize, CancellationToken.None);
    }

    private async Task<(long Book, long Held)> BalanceAsync(Guid account)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var b = await db.AccountBalances.AsNoTracking().SingleAsync(x => x.AccountId == account);
        return (b.BookBalance, b.HeldAmount);
    }

    private async Task<Hold> HoldAsync(Guid id)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Holds.AsNoTracking().SingleAsync(h => h.Id == id);
    }

    private async Task<HttpResponseMessage> ReleaseAsync(Guid holdId)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/holds/{holdId}/release");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Content = JsonContent.Create(new ReleaseHoldRequest("test"), options: Json);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Overdue_holds_are_excluded_from_reads_and_new_reservations_before_worker_runs()
    {
        var (account, holds) = await SeedAsync((300, true, HoldStatus.Active), (200, false, HoldStatus.Active));
        using var scope = fixture.Factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var balance = await services.GetRequiredService<IBalanceService>().GetBalanceAsync(account, CancellationToken.None);
        Assert.Equal(200, balance.Held.Amount);
        Assert.Equal(800, balance.Available.Amount);

        var holdService = services.GetRequiredService<IHoldService>();
        Assert.Equal("EXPIRED", (await holdService.GetHoldByIdAsync(holds[0], CancellationToken.None)).Status);
        var query = services.GetRequiredService<IHoldQueryService>();
        var expired = await query.ListAsync(new HoldListQuery(account, "EXPIRED", null), CancellationToken.None);
        var active = await query.ListAsync(new HoldListQuery(account, "ACTIVE", null), CancellationToken.None);
        Assert.Contains(expired.Items, item => item.HoldId == holds[0] && item.Status == "EXPIRED");
        Assert.DoesNotContain(active.Items, item => item.HoldId == holds[0]);

        var created = await holdService.CreateHoldAsync(new CreateHoldRequest(account, new MoneyDto(800, "IRR"),
            Guid.NewGuid(), 900, "expiry test"), "expiry-test", null, CancellationToken.None);
        Assert.Equal("ACTIVE", created.Status);
        await ExpireAsync();
        Assert.Equal((1000L, 1000L), await BalanceAsync(account));
    }

    [Fact]
    public async Task Release_of_an_overdue_hold_reports_expired_and_decrements_once()
    {
        var (account, holds) = await SeedAsync((30, true, HoldStatus.Active));
        using var response = await ReleaseAsync(holds[0]);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("EXPIRED", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        await ExpireAsync();
        Assert.Equal((1000L, 0L), await BalanceAsync(account));
    }

    [Fact]
    public async Task Concurrent_holds_cannot_reserve_expired_funds_twice()
    {
        var (account, _) = await SeedAsync((300, true, HoldStatus.Active), (200, false, HoldStatus.Active));
        async Task<bool> ReserveAsync()
        {
            using var scope = fixture.Factory.Services.CreateScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<IHoldService>().CreateHoldAsync(
                    new CreateHoldRequest(account, new MoneyDto(800, "IRR"), Guid.NewGuid(), 900, null),
                    "expiry-race", null, CancellationToken.None);
                return true;
            }
            catch (AppException error) when (error.Code == "INSUFFICIENT_FUNDS") { return false; }
        }

        var results = await Task.WhenAll(ReserveAsync(), ReserveAsync());
        Assert.Single(results, result => result);
        await ExpireAsync();
        Assert.Equal((1000L, 1000L), await BalanceAsync(account));
    }

    [Fact]
    public async Task Expires_only_overdue_active_holds()
    {
        var (account, holds) = await SeedAsync(
            (30, true, HoldStatus.Active), (20, false, HoldStatus.Active));

        await ExpireAsync();

        var overdue = await HoldAsync(holds[0]);
        Assert.Equal(HoldStatus.Expired, overdue.Status);
        Assert.NotNull(overdue.ResolvedAt);
        Assert.Equal("expired", overdue.ReleaseReason);
        Assert.Equal(HoldStatus.Active, (await HoldAsync(holds[1])).Status);
        Assert.Equal((1000L, 20L), await BalanceAsync(account));   // book بدون تغییر
    }

    [Fact]
    public async Task Already_released_hold_is_not_expired_or_subtracted_again()
    {
        // A قبلاً Release شده (held اون صفر حساب شده)؛ B هنوز فعاله و منقضی
        var (account, holds) = await SeedAsync(
            (30, true, HoldStatus.Released), (20, true, HoldStatus.Active));

        await ExpireAsync();

        Assert.Equal(HoldStatus.Released, (await HoldAsync(holds[0])).Status);
        Assert.Equal(HoldStatus.Expired, (await HoldAsync(holds[1])).Status);
        Assert.Equal(0L, (await BalanceAsync(account)).Held);      // نه منفی، نه ۳۰- اضافه
    }

    [Fact]
    public async Task Batch_size_limits_one_run_and_the_rest_follow()
    {
        var (account, holds) = await SeedAsync(
            Enumerable.Range(0, 5).Select(_ => (10L, true, HoldStatus.Active)).ToArray());

        Assert.Equal(2, await ExpireAsync(batchSize: 2));
        while (await ExpireAsync(batchSize: 2) > 0) { }

        foreach (var id in holds)
            Assert.Equal(HoldStatus.Expired, (await HoldAsync(id)).Status);
        Assert.Equal(0L, (await BalanceAsync(account)).Held);
    }

    [Fact]
    public async Task Parallel_workers_expire_each_hold_exactly_once()
    {
        var (account, holds) = await SeedAsync(
            Enumerable.Range(0, 20).Select(_ => (10L, true, HoldStatus.Active)).ToArray());

        var rounds = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ExpireAsync(100)));
        var total = rounds.Sum();
        int n;
        while ((n = await ExpireAsync(100)) > 0) total += n;   // اونایی که SKIP LOCKED رد کرد

        Assert.Equal(20, total);                               // هر Hold دقیقاً یک‌بار شمرده شد
        Assert.Equal(0L, (await BalanceAsync(account)).Held);  // و دوبار کم نشد
        foreach (var id in holds)
            Assert.Equal(HoldStatus.Expired, (await HoldAsync(id)).Status);
    }

    [Fact]
    public async Task Release_racing_with_expiry_frees_funds_once()
    {
        var (account, holds) = await SeedAsync(
            (30, true, HoldStatus.Active), (20, false, HoldStatus.Active));

        var releases = Enumerable.Range(0, 10).Select(_ => ReleaseAsync(holds[0])).ToList();
        var expiries = Enumerable.Range(0, 5).Select(_ => ExpireAsync(100)).ToList();
        var responses = await Task.WhenAll(releases);
        await Task.WhenAll(expiries);
        while (await ExpireAsync(100) > 0) { }
        try
        {
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            Assert.Contains((await HoldAsync(holds[0])).Status,
                new[] { HoldStatus.Released, HoldStatus.Expired });
            Assert.Equal(HoldStatus.Active, (await HoldAsync(holds[1])).Status);
            Assert.Equal(20L, (await BalanceAsync(account)).Held);   // فقط Hold دوم بلوکه مونده
        }
        finally { foreach (var r in responses) r.Dispose(); }
    }

    [Fact]
    public async Task Release_after_expiry_changes_nothing()
    {
        var (account, holds) = await SeedAsync(
            (30, true, HoldStatus.Active), (20, false, HoldStatus.Active));
        await ExpireAsync();

        using var response = await ReleaseAsync(holds[0]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("EXPIRED", (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("status").GetString());
        Assert.Equal(20L, (await BalanceAsync(account)).Held);
    }
}
