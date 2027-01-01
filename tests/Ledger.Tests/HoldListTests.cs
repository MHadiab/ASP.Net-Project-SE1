using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Validators;
using Ledger.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

public class HoldListTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private async Task<(Guid Account, List<Hold> Holds)> SeedAsync(
        params (HoldStatus Status, DateTimeOffset CreatedAt)[] holds)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = Guid.NewGuid();
        db.LedgerAccounts.Add(new LedgerAccount
        {
            Id = account, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = account, BookBalance = 1000 }
        });
        var entities = holds.Select(h => new Hold
        {
            AccountId = account, Amount = 10, Status = h.Status, ReferenceId = Guid.NewGuid(),
            CorrelationId = "hold-list-test", CreatedAt = h.CreatedAt, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        }).ToList();
        db.Holds.AddRange(entities);
        await db.SaveChangesAsync();
        return (account, entities);
    }

    private async Task<HttpResponseMessage> GetAsync(string query)
    {
        using var client = fixture.Factory.CreateClient();
        return await client.GetAsync($"/api/v1/holds{query}");
    }

    private async Task<PagedHoldsResponse> PageAsync(string query)
    {
        using var response = await GetAsync(query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PagedHoldsResponse>(Json))!;
    }

    private static string Cursor(string? value) => value is null ? "" : "&cursor=" + Uri.EscapeDataString(value);

    [Fact]
    public async Task Filters_by_account_status_and_transfer()
    {
        var (account, holds) = await SeedAsync(
            (HoldStatus.Active, T0), (HoldStatus.Captured, T0.AddMinutes(1)),
            (HoldStatus.Released, T0.AddMinutes(2)), (HoldStatus.Active, T0.AddMinutes(3)));
        await SeedAsync((HoldStatus.Active, T0));                       // حساب دیگه؛ نباید دیده بشه

        var all = await PageAsync($"?account_id={account}");
        Assert.Equal(4, all.Items.Count);
        Assert.All(all.Items, item => Assert.Equal(account, item.AccountId));

        var active = await PageAsync($"?account_id={account}&status=ACTIVE");
        Assert.Equal(2, active.Items.Count);
        Assert.All(active.Items, item => Assert.Equal("ACTIVE", item.Status));
        Assert.Equal(2, (await PageAsync($"?account_id={account}&status=active")).Items.Count);   // حساس به حروف نیست

        var captured = holds[1];
        var byTransfer = await PageAsync($"?account_id={account}&transfer_id={captured.ReferenceId}");
        var only = Assert.Single(byTransfer.Items);
        Assert.Equal(captured.Id, only.HoldId);
        Assert.Equal("CAPTURED", only.Status);
        Assert.Equal("IRR", only.Amount.Currency);

        Assert.Empty((await PageAsync($"?account_id={account}&status=EXPIRED")).Items);
    }

    [Fact]
    public async Task Pages_newest_first_without_gaps_or_repeats()
    {
        var (account, holds) = await SeedAsync(Enumerable.Range(0, 5)
            .Select(i => (HoldStatus.Active, T0.AddMinutes(i))).ToArray());
        var newestFirst = holds.OrderByDescending(h => h.CreatedAt).Select(h => h.Id).ToList();

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await PageAsync($"?account_id={account}&limit=2{Cursor(cursor)}");
            Assert.True(page.Items.Count <= 2);
            seen.AddRange(page.Items.Select(i => i.HoldId));
            cursor = page.NextCursor;
            Assert.True(seen.Count <= 5);
        } while (cursor is not null);

        Assert.Equal(newestFirst, seen);
    }

    [Fact]
    public async Task Holds_with_the_same_timestamp_are_neither_skipped_nor_repeated()
    {
        var (account, holds) = await SeedAsync(Enumerable.Range(0, 5)
            .Select(_ => (HoldStatus.Active, T0)).ToArray());

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await PageAsync($"?account_id={account}&limit=2{Cursor(cursor)}");
            seen.AddRange(page.Items.Select(i => i.HoldId));
            cursor = page.NextCursor;
            Assert.True(seen.Count <= 5);
        } while (cursor is not null);

        Assert.Equal(5, seen.Count);
        Assert.Equal(holds.Select(h => h.Id).Order(), seen.Order());
    }

    [Fact]
    public async Task Cursor_cannot_be_reused_with_other_filters()
    {
        var (account, _) = await SeedAsync(Enumerable.Range(0, 3)
            .Select(i => (HoldStatus.Active, T0.AddMinutes(i))).ToArray());
        var first = await PageAsync($"?account_id={account}&limit=1");
        Assert.NotNull(first.NextCursor);

        using var response = await GetAsync($"?account_id={account}&status=ACTIVE&limit=1{Cursor(first.NextCursor)}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ERROR_VALIDATION",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?limit=201")]
    [InlineData("?status=FOO")]
    [InlineData("?status=1")]
    [InlineData("?account_id=00000000-0000-0000-0000-000000000000")]
    [InlineData("?transfer_id=00000000-0000-0000-0000-000000000000")]
    [InlineData("?account_id=not-a-guid")]
    [InlineData("?cursor=not-a-cursor")]
    public async Task Invalid_queries_are_rejected(string query)
    {
        using var response = await GetAsync(query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("ERROR_VALIDATION",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Unknown_account_returns_an_empty_page()
    {
        var page = await PageAsync($"?account_id={Guid.NewGuid()}");

        Assert.Empty(page.Items);
        Assert.Null(page.NextCursor);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public void Validator_rejects_limit_out_of_range(int limit) =>
        Assert.False(new HoldListQueryValidator().Validate(new HoldListQuery(null, null, null, limit)).IsValid);

    [Theory]
    [InlineData("ACTIVE")]
    [InlineData("captured")]
    [InlineData("Released")]
    [InlineData("EXPIRED")]
    public void Validator_accepts_known_statuses(string status) =>
        Assert.True(new HoldListQueryValidator().Validate(new HoldListQuery(null, status, null)).IsValid);
}
