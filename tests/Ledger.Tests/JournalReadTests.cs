using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class JournalReadTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private async Task<(Guid Reference, Guid Account, JournalEntry[] Entries)> SeedAsync(bool sameTimestamp = false)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reference = Guid.NewGuid();
        var account = Guid.NewGuid();
        var other = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount
        {
            Id = account, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = account }
        }, new LedgerAccount
        {
            Id = other, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = other }
        });
        var times = new[] { "2026-12-11T20:29:59Z", "2026-12-11T20:30:00Z", "2026-12-12T20:30:00Z" };
        var entries = times.Select(time => new JournalEntry
        {
            EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL", ReferenceId = reference,
            Description = "read test", TotalAmount = 10, CorrelationId = "original-posting",
            CreatedBy = "tests", PostedAt = DateTimeOffset.Parse(sameTimestamp ? times[1] : time), BusinessDate = new DateOnly(2026, 12, 12),
            Lines = new List<JournalLine>
            {
                new() { AccountId = account, LineNo = 1, Direction = JournalDirection.DEBIT,
                    Amount = 10, BalanceAfter = 90, PostedAt = DateTimeOffset.Parse(time) },
                new() { AccountId = other, LineNo = 2, Direction = JournalDirection.CREDIT,
                    Amount = 10, BalanceAfter = 10, PostedAt = DateTimeOffset.Parse(time) }
            }
        }).ToArray();
        db.JournalEntries.AddRange(entries);
        await db.SaveChangesAsync();
        return (reference, account, entries);
    }

    [Fact]
    public async Task Gets_complete_entry_and_reports_reversal_without_changing_the_original()
    {
        var seed = await SeedAsync();
        var original = seed.Entries[0];
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.JournalEntries.Add(new JournalEntry
            {
                EntryType = JournalEntryType.REVERSAL, ReferenceType = "MANUAL",
                ReversesEntryId = original.Id, ReversalReason = "test correction",
                Description = "reversed", TotalAmount = 10, CorrelationId = "reversal-posting",
                CreatedBy = "tests", BusinessDate = new DateOnly(2026, 12, 12),
                Lines = original.Lines.Select(line => new JournalLine
                {
                    AccountId = line.AccountId, LineNo = line.LineNo, Amount = line.Amount,
                    Direction = line.Direction == JournalDirection.DEBIT ? JournalDirection.CREDIT : JournalDirection.DEBIT
                }).ToArray()
            });
            await db.SaveChangesAsync();
        }
        using var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "read-request");
        using var response = await client.GetAsync($"/api/v1/journal-entries/{original.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("read-request", response.Headers.GetValues("X-Correlation-ID").Single());
        var entry = (await response.Content.ReadFromJsonAsync<JournalEntryResponse>(Json))!;
        Assert.Equal(original.Id, entry.EntryId);
        Assert.Equal("original-posting", entry.CorrelationId);
        Assert.True(entry.IsReversed);
        Assert.Equal("IRR", entry.Total.Currency);
        Assert.Equal(10L, entry.Total.Amount);
        Assert.Equal(new short[] { 1, 2 }, entry.Lines.Select(line => line.LineNo));
        Assert.Equal(90L, entry.Lines[0].BalanceAfter);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_in_descending_order_without_duplicates_and_binds_cursor_to_filters(bool sameTimestamp)
    {
        var seed = await SeedAsync(sameTimestamp);
        using var client = fixture.Factory.CreateClient();
        var path = $"/api/v1/journal-entries?reference_id={seed.Reference}&account_id={seed.Account}&entry_type=ADJUSTMENT&limit=1";
        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = (await client.GetFromJsonAsync<PagedJournalEntries>(path
                + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), Json))!;
            seen.Add(Assert.Single(page.Items).EntryId);
            cursor = page.NextCursor;
            if (seen.Count == 1)
            {
                Assert.NotNull(cursor);
                using var invalid = await client.GetAsync(path.Replace("ADJUSTMENT", "OPENING_BALANCE")
                    + "&cursor=" + Uri.EscapeDataString(cursor));
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            }
            Assert.True(seen.Count <= 3);
        } while (cursor is not null);
        Assert.Equal(seed.Entries.OrderByDescending(entry => entry.PostedAt)
            .ThenByDescending(entry => entry.EntryNumber).Select(entry => entry.Id), seen);
    }

    [Theory]
    [InlineData("2026-12-12", "2026-12-13")]
    [InlineData("2026-12-11T20:30:00Z", "2026-12-12T20:30:00Z")]
    public async Task Date_filters_use_Tehran_midnight_and_a_half_open_range(string from, string to)
    {
        var seed = await SeedAsync();
        using var client = fixture.Factory.CreateClient();
        var page = (await client.GetFromJsonAsync<PagedJournalEntries>(
            $"/api/v1/journal-entries?reference_id={seed.Reference}&from={from}&to={to}", Json))!;
        Assert.Equal(seed.Entries[1].Id, Assert.Single(page.Items).EntryId);
        Assert.Null(page.NextCursor);
    }

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=201")]
    [InlineData("limit=bad")]
    [InlineData("entry_type=1")]
    [InlineData("entry_type=invalid")]
    [InlineData("account_id=not-a-uuid")]
    [InlineData("reference_id=00000000-0000-0000-0000-000000000000")]
    [InlineData("from=invalid")]
    [InlineData("from=2026-12-12T00:00:00")]
    [InlineData("from=2026-12-13&to=2026-12-12")]
    [InlineData("cursor=invalid")]
    public async Task Invalid_queries_return_validation_problem(string query)
    {
        using var client = fixture.Factory.CreateClient();
        using var response = await client.GetAsync("/api/v1/journal-entries?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ERROR_VALIDATION", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Missing_entry_is_not_found_and_unmatched_list_is_empty()
    {
        using var client = fixture.Factory.CreateClient();
        using var response = await client.GetAsync($"/api/v1/journal-entries/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("NOT_FOUND", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using var invalid = await client.GetAsync("/api/v1/journal-entries/not-a-uuid");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var page = (await client.GetFromJsonAsync<PagedJournalEntries>(
            $"/api/v1/journal-entries?reference_id={Guid.NewGuid()}", Json))!;
        Assert.Empty(page.Items);
        Assert.Null(page.NextCursor);
    }
}
