using System.Net.Http.Json;
using System.Text.Json;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class TrialBalanceVolumeTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    [Fact]
    public async Task Cumulative_reports_match_each_account_and_gross_totals_across_three_days()
    {
        const int pairs = 100;
        var ids = Enumerable.Range(0, pairs * 2 + 1).Select(_ => Guid.NewGuid()).ToArray();
        var start = new DateOnly(2026, 12, 11);
        Guid[] registered;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.JournalEntries.AnyAsync());
            foreach (var id in ids)
                db.LedgerAccounts.Add(new LedgerAccount { Id = id, AccountType = AccountType.CUSTOMER,
                    Balance = new AccountBalance { AccountId = id } });

            // Each pair moves 10, 20, 30 units forward and 1, 2, 3 back, scaled by pair number.
            for (var day = 1; day <= 3; day++)
            {
                var date = start.AddDays(day - 1);
                var time = new DateTimeOffset(date.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc));
                for (var i = 0; i < pairs; i++)
                {
                    var a = ids[2 * i];
                    var b = ids[2 * i + 1];
                    var unit = day * (i + 1);
                    AddEntry(a, b, 10 * unit);
                    AddEntry(b, a, unit);
                }

                void AddEntry(Guid debit, Guid credit, int amount)
                {
                    db.JournalEntries.Add(new JournalEntry
                    {
                        EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
                        ReferenceId = Guid.NewGuid(), Description = "trial volume", TotalAmount = amount,
                        CorrelationId = "trial-volume", CreatedBy = "tests", PostedAt = time,
                        BusinessDate = date, Lines = new List<JournalLine>
                        {
                            new() { AccountId = debit, LineNo = 1, Direction = JournalDirection.DEBIT,
                                Amount = amount, PostedAt = time },
                            new() { AccountId = credit, LineNo = 2, Direction = JournalDirection.CREDIT,
                                Amount = amount, PostedAt = time }
                        }
                    });
                }
            }
            await db.SaveChangesAsync();
            registered = await db.LedgerAccounts.Select(a => a.Id).ToArrayAsync();
        }

        using var client = fixture.Factory.CreateClient();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        foreach (var (offset, factor) in new[] { (-1, 0L), (0, 1L), (1, 3L), (2, 6L) })
        {
            var date = start.AddDays(offset);
            var report = await client.GetFromJsonAsync<TrialBalanceResponse>(
                $"/api/v1/reports/trial-balance?as_of_date={date:yyyy-MM-dd}", json);
            Assert.NotNull(report);
            Assert.Equal(date, report.AsOfDate);
            Assert.True(report.IsBalanced);
            var gross = 11L * factor * pairs * (pairs + 1) / 2;
            Assert.Equal(gross, report.TotalDebit);
            Assert.Equal(gross, report.TotalCredit);
            var rows = report.Accounts.ToDictionary(a => a.AccountId);
            Assert.True(registered.ToHashSet().SetEquals(rows.Keys));
            for (var i = 0; i < pairs; i++)
            {
                var unit = factor * (i + 1);
                Check(rows[ids[2 * i]], 10 * unit, unit);
                Check(rows[ids[2 * i + 1]], unit, 10 * unit);
            }
            Check(rows[ids[^1]], 0, 0);
        }
    }

    private static void Check(TrialBalanceAccount row, long debit, long credit)
    {
        Assert.Equal(debit, row.TotalDebit);
        Assert.Equal(credit, row.TotalCredit);
        Assert.Equal(credit - debit, row.Balance);
    }
}
