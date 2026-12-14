using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

public class StatementTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<Guid> SeedAsync()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = Guid.NewGuid();
        var other = Guid.NewGuid();
        db.LedgerAccounts.AddRange(
            new LedgerAccount { Id = account, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = account, BookBalance = 100 } },
            new LedgerAccount { Id = other, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = other } });
        var postings = new (string At, JournalDirection Direction, long Amount, long After)[]
        {
            ("2026-12-11T20:29:59Z", JournalDirection.CREDIT, 100, 100),
            ("2026-12-11T20:30:00Z", JournalDirection.DEBIT, 30, 70),
            ("2026-12-12T12:00:00Z", JournalDirection.CREDIT, 50, 120),
            ("2026-12-12T20:30:00Z", JournalDirection.DEBIT, 20, 100),
        };
        foreach (var p in postings)
        {
            var at = DateTimeOffset.Parse(p.At);
            db.JournalEntries.Add(new JournalEntry
            {
                EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
                Description = "statement test", TotalAmount = p.Amount, CorrelationId = "statement-test",
                CreatedBy = "tests", PostedAt = at, BusinessDate = new DateOnly(2026, 12, 12),
                Lines = new List<JournalLine>
                {
                    new() { AccountId = account, LineNo = 1, Direction = p.Direction,
                        Amount = p.Amount, BalanceAfter = p.After, PostedAt = at },
                    new() { AccountId = other, LineNo = 2,
                        Direction = p.Direction == JournalDirection.CREDIT ? JournalDirection.DEBIT : JournalDirection.CREDIT,
                        Amount = p.Amount, BalanceAfter = p.Amount, PostedAt = at }
                }
            });
        }
        await db.SaveChangesAsync();
        return account;
    }

    private async Task<HttpResponseMessage> GetAsync(Guid account, string query)
    {
        using var client = fixture.Factory.CreateClient();
        return await client.GetAsync($"/api/v1/ledger-accounts/{account}/statement{query}");
    }

    private async Task<StatementResponse> StatementAsync(Guid account, string query)
    {
        using var response = await GetAsync(account, query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<StatementResponse>(Json))!;
    }

    private static async Task<string> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;

    [Fact]
    public async Task Plain_dates_use_the_Tehran_day_and_include_the_whole_last_day()
    {
        var account = await SeedAsync();

        var statement = await StatementAsync(account, "?from=2026-12-12&to=2026-12-12");

        // ۲۳:۵۹:۵۹ روز قبل و ۰۰:۰۰:۰۰ روز بعد بیرونن؛ ۰۰:۰۰:۰۰ خود روز داخله
        Assert.Equal(new long[] { 120, 70 }, statement.Items.Select(i => i.BalanceAfter));
        Assert.Equal(100L, statement.OpeningBalance.Amount);
        Assert.Equal(120L, statement.ClosingBalance.Amount);
        Assert.Equal("IRR", statement.OpeningBalance.Currency);
    }

    [Fact]
    public async Task Timestamps_include_from_and_exclude_to()
    {
        var account = await SeedAsync();

        var statement = await StatementAsync(account,
            "?from=2026-12-11T20:30:00Z&to=2026-12-12T20:30:00Z");

        Assert.Equal(new long[] { 120, 70 }, statement.Items.Select(i => i.BalanceAfter));
        Assert.Equal(100L, statement.OpeningBalance.Amount);
        Assert.Equal(120L, statement.ClosingBalance.Amount);
    }

    [Fact]
    public async Task Opening_plus_movements_equals_closing()
    {
        var account = await SeedAsync();

        var statement = await StatementAsync(account, "?from=2026-12-11&to=2026-12-13");

        var credits = statement.Items.Where(i => i.Direction == "CREDIT").Sum(i => i.Amount);
        var debits = statement.Items.Where(i => i.Direction == "DEBIT").Sum(i => i.Amount);
        Assert.Equal(4, statement.Items.Count);
        Assert.Equal(0L, statement.OpeningBalance.Amount);
        Assert.Equal(statement.OpeningBalance.Amount + credits - debits, statement.ClosingBalance.Amount);
    }

    [Fact]
    public async Task Empty_range_returns_no_items_and_equal_balances()
    {
        var account = await SeedAsync();

        var statement = await StatementAsync(account, "?from=2026-12-20&to=2026-12-21");

        Assert.Empty(statement.Items);
        Assert.Null(statement.NextCursor);
        Assert.Equal(100L, statement.OpeningBalance.Amount);
        Assert.Equal(100L, statement.ClosingBalance.Amount);
    }

    [Fact]
    public async Task Pages_newest_first_without_duplicates_and_binds_cursor_to_the_range()
    {
        var account = await SeedAsync();
        var seen = new List<long>();
        string? cursor = null;
        var first = true;
        do
        {
            var statement = await StatementAsync(account, "?from=2026-12-11&to=2026-12-12&limit=1"
                + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            seen.Add(Assert.Single(statement.Items).BalanceAfter);
            Assert.Equal(0L, statement.OpeningBalance.Amount);          // همه‌ی صفحه‌ها یک‌دست
            Assert.Equal(120L, statement.ClosingBalance.Amount);
            cursor = statement.NextCursor;
            if (first)
            {
                first = false;
                Assert.NotNull(cursor);
                using var other = await GetAsync(account,
                    "?from=2026-12-11&to=2026-12-13&limit=1&cursor=" + Uri.EscapeDataString(cursor!));
                Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
            }
            Assert.True(seen.Count <= 3);
        } while (cursor is not null);

        Assert.Equal(new long[] { 120, 70, 100 }, seen);
    }

    [Theory]
    [InlineData("?from=2026-12-13&to=2026-12-12", "INVALID_DATE_RANGE")]
    [InlineData("?from=2025-01-01&to=2026-12-12", "INVALID_DATE_RANGE")]
    [InlineData("?from=12-12-2026", "ERROR_VALIDATION")]
    [InlineData("?limit=201", "ERROR_VALIDATION")]
    [InlineData("?limit=0", "ERROR_VALIDATION")]
    [InlineData("?cursor=not-a-cursor", "ERROR_VALIDATION")]
    public async Task Invalid_queries_are_rejected(string query, string code)
    {
        var account = await SeedAsync();

        using var response = await GetAsync(account, query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, await CodeAsync(response));
    }

    [Fact]
    public async Task Unknown_account_returns_404()
    {
        using var response = await GetAsync(Guid.NewGuid(), "?from=2026-12-12&to=2026-12-12");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("NOT_FOUND", await CodeAsync(response));
    }
}