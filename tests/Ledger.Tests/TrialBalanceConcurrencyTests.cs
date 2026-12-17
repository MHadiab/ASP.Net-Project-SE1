using System.Data.Common;
using Ledger.Tests.Infrastructure;
using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class TrialBalanceConcurrencyTests(PostgresTestFixture fixture)
    : IClassFixture<PostgresTestFixture>
{
    [Fact]
    public async Task Commit_after_reader_opens_is_visible_only_to_next_report()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var scope = fixture.Factory.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<AppDbContext>>();
        var debit = Guid.NewGuid();
        var credit = Guid.NewGuid();
        foreach (var id in new[] { debit, credit })
            writer.LedgerAccounts.Add(new LedgerAccount
            {
                Id = id, AccountType = AccountType.CUSTOMER,
                Balance = new AccountBalance { AccountId = id }
            });
        await writer.SaveChangesAsync(ct);

        var date = new DateOnly(2027, 1, 11);
        var time = new DateTimeOffset(2027, 1, 11, 10, 0, 0, TimeSpan.Zero);
        await using var tx = await writer.Database.BeginTransactionAsync(ct);
        writer.JournalEntries.Add(new JournalEntry
        {
            EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
            ReferenceId = Guid.NewGuid(), Description = "snapshot boundary", TotalAmount = 50,
            CorrelationId = Guid.NewGuid().ToString(), CreatedBy = "tests", PostedAt = time,
            BusinessDate = date, Lines = new List<JournalLine>
            {
                new() { AccountId = debit, LineNo = 1, Direction = JournalDirection.DEBIT,
                    Amount = 50, PostedAt = time },
                new() { AccountId = credit, LineNo = 2, Direction = JournalDirection.CREDIT,
                    Amount = 50, PostedAt = time }
            }
        });
        await writer.SaveChangesAsync(ct);

        // Separate connection: commit after ExecuteReaderAsync, before EF consumes the rows.
        var hook = new CommitOnFirstReader(token => tx.CommitAsync(token));
        await using var reader = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options)
            .AddInterceptors(hook).Options);
        var first = await new TrialBalanceService(reader).GetAsync(date, ct);
        Assert.True(hook.Committed);
        await using var fresh = new AppDbContext(options);
        var next = await new TrialBalanceService(fresh).GetAsync(date, ct);

        foreach (var id in new[] { debit, credit })
        {
            var prior = first.Accounts.Single(a => a.AccountId == id);
            var current = next.Accounts.Single(a => a.AccountId == id);
            Assert.Equal((0L, 0L, 0L), (prior.TotalDebit, prior.TotalCredit, prior.Balance));
            Assert.Equal(id == debit ? (50L, 0L, -50L) : (0L, 50L, 50L),
                (current.TotalDebit, current.TotalCredit, current.Balance));
        }
        Assert.True(first.IsBalanced);
        Assert.True(next.IsBalanced);
        Assert.Equal(50L, next.TotalDebit - first.TotalDebit);
        Assert.Equal(50L, next.TotalCredit - first.TotalCredit);
    }

    private sealed class CommitOnFirstReader(Func<CancellationToken, Task> commit) : DbCommandInterceptor
    {
        public bool Committed { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!Committed)
            {
                await commit(cancellationToken);
                Committed = true;
            }
            return result;
        }
    }
}
