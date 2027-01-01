using System.Net.Http.Json;
using System.Text.Json;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class AuditReconciliationTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    [Fact]
    public async Task Journal_and_trial_balance_agree_with_books_before_and_after_reversal()
    {
        var a = Account(AccountType.CUSTOMER);
        var b = Account(AccountType.CUSTOMER);
        var reference = Guid.NewGuid();
        Guid cashId;
        Guid transferId;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            cashId = await db.LedgerAccounts.Where(account => account.SystemCode == SystemAccountCode.CASH_ISSUANCE)
                .Select(account => account.Id).SingleAsync();
            db.LedgerAccounts.AddRange(a, b);
            await db.SaveChangesAsync();
            var posting = new PostingService(db);
            var opening = Entry(cashId, a.Id, 100, Guid.NewGuid());
            opening.EntryType = JournalEntryType.OPENING_BALANCE;
            opening.ReferenceType = "MANUAL";
            await posting.PostAsync(opening);
            transferId = (await posting.PostAsync(Entry(a.Id, b.Id, 40, reference))).Id;
        }

        using var client = fixture.Factory.CreateClient();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        const string journal = "/api/v1/journal-entries";
        var trace = await client.GetFromJsonAsync<PagedJournalEntries>($"{journal}?reference_id={reference}", json);
        Assert.Equal(transferId, Assert.Single(trace!.Items).EntryId);
        await CheckAsync(false);

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = new ReverseService(db, new PostingService(db));
            var reversal = await service.ReverseAsync(transferId, new ReverseEntryRequest("Correction"),
                "audit-reversal", CancellationToken.None);
            Assert.Equal(transferId, reversal.ReversesEntryId);
        }
        await CheckAsync(true);

        async Task CheckAsync(bool reversed)
        {
            var original = await client.GetFromJsonAsync<JournalEntryResponse>($"{journal}/{transferId}", json);
            Assert.Equal(reversed, original!.IsReversed);
            Assert.Equal(reference, original.ReferenceId);
            // Every posting in this scenario touches A. Its filter must retain both sides.
            var page = await client.GetFromJsonAsync<PagedJournalEntries>($"{journal}?account_id={a.Id}", json);
            Assert.Null(page!.NextCursor);
            Assert.Equal(reversed ? 3 : 2, page.Items.Count());
            var lines = page.Items.SelectMany(e => e.Lines).ToArray();
            Assert.Equal(reversed ? 6 : 4, lines.Length);
            var report = await client.GetFromJsonAsync<JsonElement>("/api/v1/reports/trial-balance");
            Assert.True(report.GetProperty("is_balanced").GetBoolean());
            var turnover = reversed ? 180L : 140L;
            Assert.Equal(turnover, report.GetProperty("total_debit").GetInt64());
            Assert.Equal(turnover, report.GetProperty("total_credit").GetInt64());
            var rows = report.GetProperty("accounts").EnumerateArray()
                .ToDictionary(row => row.GetProperty("account_id").GetGuid());
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var books = await db.AccountBalances.AsNoTracking().ToDictionaryAsync(x => x.AccountId, x => x.BookBalance);
            CheckAccount(cashId, 100, 0);
            CheckAccount(a.Id, 40, reversed ? 140 : 100);
            CheckAccount(b.Id, reversed ? 40 : 0, 40);

            void CheckAccount(Guid id, long debit, long credit)
            {
                long Sum(string direction) => lines.Where(l => l.AccountId == id && l.Direction == direction).Sum(l => l.Amount);
                Assert.Equal(debit, Sum("DEBIT"));
                Assert.Equal(credit, Sum("CREDIT"));
                Assert.Equal(debit, rows[id].GetProperty("total_debit").GetInt64());
                Assert.Equal(credit, rows[id].GetProperty("total_credit").GetInt64());
                Assert.Equal(credit - debit, rows[id].GetProperty("balance").GetInt64());
                Assert.Equal(credit - debit, books[id]);
            }
        }
    }

    private static LedgerAccount Account(AccountType type)
    {
        var id = Guid.NewGuid();
        return new LedgerAccount { Id = id, AccountType = type, Balance = new AccountBalance { AccountId = id } };
    }

    private static JournalEntry Entry(Guid from, Guid to, long amount, Guid reference) => new()
    {
        EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER", ReferenceId = reference,
        Description = "Audit reconciliation", CorrelationId = Guid.NewGuid().ToString(), CreatedBy = "Ledger.Tests",
        Lines = new List<JournalLine>
        {
            new() { AccountId = from, Direction = JournalDirection.DEBIT, Amount = amount },
            new() { AccountId = to, Direction = JournalDirection.CREDIT, Amount = amount }
        }
    };
}
