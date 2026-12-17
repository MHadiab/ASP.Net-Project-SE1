using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class TrialBalanceTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private const string Url = "/api/v1/reports/trial-balance";

    [Fact]
    public async Task Report_requires_ledger_read_scope()
    {
        var reader = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var holds = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        using var host = fixture.Factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceAuth:Enabled"] = "true",
                ["ServiceAuth:Clients:0:ClientId"] = "S6",
                ["ServiceAuth:Clients:0:TokenSha256"] = Hash(reader),
                ["ServiceAuth:Clients:0:Scopes:0"] = "ledger.read",
                ["ServiceAuth:Clients:1:ClientId"] = "holds-only",
                ["ServiceAuth:Clients:1:TokenSha256"] = Hash(holds),
                ["ServiceAuth:Clients:1:Scopes:0"] = "ledger.holds"
            })));
        using var client = host.CreateClient();
        using var anonymous = await client.GetAsync(Url);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", holds);
        using var forbidden = await client.GetAsync(Url);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reader);
        using var allowed = await client.GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Repeated_reports_preserve_balances_and_journal_counts()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.LedgerAccounts.Add(new LedgerAccount { Id = id, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = id } });
        await db.SaveChangesAsync();
        var balances = db.AccountBalances.AsNoTracking().OrderBy(b => b.AccountId)
            .Select(b => new { b.AccountId, b.BookBalance, b.HeldAmount, b.Version, b.UpdatedAt });
        var before = await balances.ToArrayAsync();
        Assert.Contains(before, b => b.AccountId == id);
        var entries = await db.JournalEntries.CountAsync();
        var lines = await db.JournalLines.CountAsync();
        using var client = fixture.Factory.CreateClient();
        const string path = Url + "?as_of_date=2027-01-11";
        var first = await client.GetStringAsync(path);
        Assert.Equal(first, await client.GetStringAsync(path));
        Assert.Equal(entries, await db.JournalEntries.CountAsync());
        Assert.Equal(lines, await db.JournalLines.CountAsync());
        Assert.Equal(before, await balances.ToArrayAsync());
    }

    [Fact]
    public async Task Defaults_to_Tehran_today_and_echoes_request_id()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran");
        DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
        using var client = fixture.Factory.CreateClient();
        var trace = Guid.NewGuid().ToString();
        client.DefaultRequestHeaders.Add("X-Correlation-ID", trace);
        var before = Today();
        using var response = await client.GetAsync(Url);
        var after = Today();
        response.EnsureSuccessStatusCode();
        Assert.Equal(trace, Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.InRange(report.GetProperty("as_of_date").Deserialize<DateOnly>(), before, after);
    }

    [Fact]
    public async Task Account_without_postings_has_zero_movements_and_balance()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.LedgerAccounts.Add(new LedgerAccount { Id = id, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = id } });
        await db.SaveChangesAsync();
        using var client = fixture.Factory.CreateClient();
        var report = await client.GetFromJsonAsync<JsonElement>(Url);
        var row = report.GetProperty("accounts").EnumerateArray()
            .Single(a => a.GetProperty("account_id").GetGuid() == id);
        Assert.Equal(0L, row.GetProperty("total_debit").GetInt64());
        Assert.Equal(0L, row.GetProperty("total_credit").GetInt64());
        Assert.Equal(0L, row.GetProperty("balance").GetInt64());
    }

    [Fact]
    public async Task Reversal_offsets_only_from_its_business_date_and_keeps_gross_turnover()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        foreach (var id in new[] { a, b })
            db.LedgerAccounts.Add(new LedgerAccount { Id = id, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = id } });

        // Both entries are posted on the same UTC day, across Tehran midnight.
        JournalEntry Entry(DateTimeOffset time, int day, Guid debit, Guid credit) => new()
        {
            EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
            ReferenceId = Guid.NewGuid(), Description = "audit", TotalAmount = 50,
            CorrelationId = Guid.NewGuid().ToString(), CreatedBy = "tests", PostedAt = time,
            BusinessDate = new DateOnly(2027, 1, day), Lines = new List<JournalLine>
            {
                new() { AccountId = debit, LineNo = 1, Direction = JournalDirection.DEBIT,
                    Amount = 50, PostedAt = time },
                new() { AccountId = credit, LineNo = 2, Direction = JournalDirection.CREDIT,
                    Amount = 50, PostedAt = time }
            }
        };
        var time = new DateTimeOffset(2027, 1, 10, 20, 29, 59, TimeSpan.Zero);
        var original = Entry(time, 10, a, b);
        db.JournalEntries.Add(original);
        await db.SaveChangesAsync();
        var reversal = Entry(time.AddSeconds(1), 11, b, a);
        reversal.EntryType = JournalEntryType.REVERSAL;
        reversal.ReversesEntryId = original.Id;
        reversal.ReversalReason = "test correction";
        db.JournalEntries.Add(reversal);
        await db.SaveChangesAsync();

        using var client = fixture.Factory.CreateClient();
        async Task<JsonElement> Account(string date)
        {
            var report = await client.GetFromJsonAsync<JsonElement>($"{Url}?as_of_date={date}");
            return report.GetProperty("accounts").EnumerateArray()
                .Single(row => row.GetProperty("account_id").GetGuid() == a);
        }
        var before = await Account("2027-01-10");
        Assert.Equal(-50L, before.GetProperty("balance").GetInt64());
        var after = await Account("2027-01-11");
        Assert.Equal(50L, after.GetProperty("total_debit").GetInt64());
        Assert.Equal(50L, after.GetProperty("total_credit").GetInt64());
        Assert.Equal(0L, after.GetProperty("balance").GetInt64());
    }

    [Theory]
    [InlineData("2026-02-29")]
    [InlineData("")]
    [InlineData("2026-12-12&as_of_date=2026-12-13")]
    public async Task Rejects_invalid_dates(string input)
    {
        using var client = fixture.Factory.CreateClient();
        using var response = await client.GetAsync($"{Url}?as_of_date={input}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Includes_prior_and_same_day_but_not_future_postings()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var debit = Guid.NewGuid();
        var credit = Guid.NewGuid();
        foreach (var id in new[] { debit, credit })
            db.LedgerAccounts.Add(new LedgerAccount { Id = id, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = id } });
        foreach (var day in new[] { 11, 12, 13 })
        {
            var time = new DateTimeOffset(2026, 12, day, 10, 0, 0, TimeSpan.Zero);
            db.JournalEntries.Add(new JournalEntry
            {
                EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
                ReferenceId = Guid.NewGuid(), Description = "trial balance", TotalAmount = day,
                CorrelationId = "trial-test", CreatedBy = "tests", PostedAt = time,
                BusinessDate = new DateOnly(2026, 12, day), Lines = new List<JournalLine>
                {
                    new() { AccountId = debit, LineNo = 1, Direction = JournalDirection.DEBIT,
                        Amount = day, PostedAt = time },
                    new() { AccountId = credit, LineNo = 2, Direction = JournalDirection.CREDIT,
                        Amount = day, PostedAt = time }
                }
            });
        }
        await db.SaveChangesAsync();
        using var client = fixture.Factory.CreateClient();
        var report = await client.GetFromJsonAsync<JsonElement>($"{Url}?as_of_date=2026-12-12");
        Assert.Equal("2026-12-12", report.GetProperty("as_of_date").GetString());
        Assert.True(report.GetProperty("is_balanced").GetBoolean());
        Assert.Equal(23L, report.GetProperty("total_debit").GetInt64());
        Assert.Equal(23L, report.GetProperty("total_credit").GetInt64());
        var rows = report.GetProperty("accounts").EnumerateArray()
            .ToDictionary(a => a.GetProperty("account_id").GetGuid());
        Assert.Equal(-23L, rows[debit].GetProperty("balance").GetInt64());
        Assert.Equal(23L, rows[credit].GetProperty("balance").GetInt64());
        Assert.Equal("CUSTOMER", rows[credit].GetProperty("account_type").GetString());
    }
}
