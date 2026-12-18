using System.Net.Http.Json;
using System.Text.Json;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class JournalVolumeTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    [Fact]
    public async Task Max_limit_pages_return_every_entry_once_in_order_across_timestamp_ties()
    {
        const int limit = 200;
        var reference = Guid.NewGuid();
        var debit = Guid.NewGuid();
        var credit = Guid.NewGuid();
        var start = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        Guid[] expected;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var id in new[] { debit, credit })
                db.LedgerAccounts.Add(new LedgerAccount
                {
                    Id = id, AccountType = AccountType.CUSTOMER,
                    Balance = new AccountBalance { AccountId = id }
                });

            // Interleave three timestamp groups of 151 so both page breaks split ties.
            var entries = Enumerable.Range(0, 453).Select(i =>
            {
                var time = start.AddMinutes(i % 3);
                return new JournalEntry
                {
                    EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
                    ReferenceId = reference, Description = "journal pagination", TotalAmount = 10,
                    CorrelationId = $"page-{i}", CreatedBy = "tests", PostedAt = time,
                    BusinessDate = new DateOnly(2026, 12, 12),
                    Lines = new List<JournalLine>
                    {
                        new() { AccountId = debit, LineNo = 1, Direction = JournalDirection.DEBIT,
                            Amount = 10, BalanceAfter = 4520 - i * 10, PostedAt = time },
                        new() { AccountId = credit, LineNo = 2, Direction = JournalDirection.CREDIT,
                            Amount = 10, BalanceAfter = (i + 1) * 10, PostedAt = time }
                    }
                };
            }).ToArray();
            db.JournalEntries.AddRange(entries);
            await db.SaveChangesAsync();
            expected = entries.OrderByDescending(e => e.PostedAt).ThenByDescending(e => e.EntryNumber)
                .Select(e => e.Id).ToArray();
        }

        using var client = fixture.Factory.CreateClient();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var url = $"/api/v1/journal-entries?reference_id={reference}&limit={limit}";
        var seen = new HashSet<Guid>();
        string? cursor = null;
        for (var offset = 0; offset < expected.Length; offset += limit)
        {
            var suffix = cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor);
            var page = await client.GetFromJsonAsync<PagedJournalEntries>(url + suffix, json);
            Assert.NotNull(page);
            var ids = page.Items.Select(item => item.EntryId).ToArray();
            Assert.Equal(expected.Skip(offset).Take(limit).ToArray(), ids);
            foreach (var id in ids) Assert.True(seen.Add(id), $"Duplicate entry: {id}");
            cursor = page.NextCursor;
            if (offset + limit < expected.Length) Assert.False(string.IsNullOrWhiteSpace(cursor));
            else Assert.Null(cursor);
        }
        Assert.Equal(expected.Length, seen.Count);
    }
}
