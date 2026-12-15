using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class ReversalPostingTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private async Task<JournalEntry> SeedAsync(bool repeatedAccount = false)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        db.LedgerAccounts.AddRange(new LedgerAccount
        {
            Id = source, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = source, BookBalance = 100 }
        }, new LedgerAccount
        {
            Id = destination, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = destination }
        });
        await db.SaveChangesAsync();
        var lines = new List<JournalLine>
        {
            new() { AccountId = source, Direction = JournalDirection.DEBIT, Amount = repeatedAccount ? 40 : 80 },
            new() { AccountId = destination, Direction = JournalDirection.CREDIT, Amount = 80 }
        };
        if (repeatedAccount) lines.Add(new JournalLine { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 40 });
        return await new PostingService(db).PostAsync(new JournalEntry
        {
            EntryType = JournalEntryType.TRANSFER_INTERNAL, ReferenceType = "TRANSFER", ReferenceId = Guid.NewGuid(),
            Description = "Original CSTAR-2", CorrelationId = "reversal-tests", CreatedBy = "Ledger.Tests", Lines = lines
        });
    }

    private static JournalEntry Reverse(JournalEntry original) => new()
    {
        EntryType = JournalEntryType.REVERSAL, ReversesEntryId = original.Id,
        ReferenceType = original.ReferenceType, ReferenceId = original.ReferenceId, HoldId = original.HoldId,
        Currency = original.Currency, ReversalReason = "Correction", ReversalCaseId = "case-2",
        Description = "Correction", CorrelationId = "reversal-tests", CreatedBy = "Ledger.Tests",
        Lines = original.Lines.OrderBy(line => line.Direction == JournalDirection.DEBIT ? 0 : 1)
            .Select(line => new JournalLine { AccountId = line.AccountId, Amount = line.Amount,
                Direction = line.Direction == JournalDirection.DEBIT ? JournalDirection.CREDIT : JournalDirection.DEBIT }).ToList()
    };

    [Theory]
    [InlineData("amount")]
    [InlineData("reference")]
    [InlineData("reference-type")]
    [InlineData("hold")]
    [InlineData("direction")]
    [InlineData("merged-lines")]
    public async Task Posting_rejects_balanced_but_inexact_reversals_without_financial_effects(string mismatch)
    {
        var original = await SeedAsync(repeatedAccount: mismatch == "merged-lines");
        var entry = Reverse(original);
        switch (mismatch)
        {
            case "amount": foreach (var line in entry.Lines) line.Amount = 30; break;
            case "reference": entry.ReferenceId = Guid.NewGuid(); break;
            case "reference-type": entry.ReferenceType = "MANUAL"; break;
            case "hold": entry.HoldId = Guid.NewGuid(); break;
            case "direction":
                foreach (var line in entry.Lines) line.Direction = line.Direction == JournalDirection.DEBIT
                    ? JournalDirection.CREDIT : JournalDirection.DEBIT;
                break;
            case "merged-lines":
                var credits = entry.Lines.Where(line => line.Direction == JournalDirection.CREDIT).ToArray();
                entry.Lines.Remove(credits[1]);
                credits[0].Amount = 80;
                break;
        }
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var error = await Assert.ThrowsAsync<AppException>(() => new PostingService(db).PostAsync(entry));
        Assert.Equal("ERROR_VALIDATION", error.Code);
        Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == original.Id));
        Assert.False(await db.Set<OutboxMessage>().AnyAsync(row => row.AggregateId == entry.Id));
        foreach (var accountId in original.Lines.Select(line => line.AccountId).Distinct())
        {
            var expected = original.Lines.Where(line => line.AccountId == accountId).OrderBy(line => line.LineNo).Last().BalanceAfter;
            Assert.Equal(expected, (await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == accountId)).BookBalance);
        }
    }

    [Fact]
    public async Task Posting_and_reverse_service_share_one_original_lock()
    {
        var original = await SeedAsync();
        using var blockerScope = fixture.Factory.Services.CreateScope();
        var blocker = blockerScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await blocker.Database.BeginTransactionAsync();
        await blocker.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"reverse:" + original.Id}, 0))");
        async Task<string> TryReverse(bool direct)
        {
            using var scope = fixture.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            try
            {
                if (direct) await new PostingService(db).PostAsync(Reverse(original));
                else await new ReverseService(db, new PostingService(db)).ReverseAsync(original.Id,
                    new ReverseEntryRequest("Correction"), "reversal-tests", CancellationToken.None);
                return "POSTED";
            }
            catch (AppException error) { return error.Code; }
        }
        var attempts = new[] { TryReverse(true), TryReverse(false) };
        var waiting = 0;
        for (var attempt = 0; attempt < 100 && waiting < 2; attempt++)
        {
            waiting = await blocker.Database.SqlQueryRaw<int>("""
                SELECT count(*)::int AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                """).SingleAsync();
            if (waiting < 2) await Task.Delay(25);
        }
        Assert.True(waiting >= 2);
        await transaction.CommitAsync();
        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(results, result => result == "POSTED");
        Assert.Single(results, result => result == "ENTRY_ALREADY_REVERSED");
        Assert.Equal(1, await blocker.JournalEntries.CountAsync(row => row.ReversesEntryId == original.Id));
    }

    [Fact]
    public async Task Late_receipt_failure_rolls_back_journal_balances_and_outbox_and_allows_same_key_retry()
    {
        var original = await SeedAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        const string key = "cstar2-late-receipt-failure";
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION cstar2_fail_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.operation = 'reverse-journal' AND NEW.key = 'cstar2-late-receipt-failure' AND NEW.response_json IS NOT NULL
                THEN RAISE EXCEPTION 'Injected receipt failure'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER cstar2_fail_receipt BEFORE UPDATE ON idempotency_keys
                FOR EACH ROW EXECUTE FUNCTION cstar2_fail_receipt();
            """);
        var service = new ReverseService(db, new PostingService(db));
        var idempotency = new IdempotencyService(db);
        var request = new ReverseEntryRequest("Correction", "audit-case");
        try
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => idempotency.ExecuteAsync("reverse-journal", key,
                request, 201, () => service.ReverseAsync(original.Id, request, "reversal-tests", CancellationToken.None), CancellationToken.None));
            Assert.False(await db.JournalEntries.AnyAsync(row => row.ReversesEntryId == original.Id));
            Assert.False(await db.Set<IdempotencyRecord>().AnyAsync(row => row.Key == key));
            Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(row => row.AggregateId == original.Id));
            Assert.Equal(1, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM outbox WHERE payload -> 'data' ->> 'reference_id' = {original.ReferenceId!.Value.ToString()}
                """).SingleAsync());
            var accountIds = original.Lines.Select(line => line.AccountId).ToArray();
            Assert.Equal(1, await db.JournalEntries.CountAsync(row => row.Lines.Any(line => accountIds.Contains(line.AccountId))));
            foreach (var line in original.Lines)
            {
                var balance = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == line.AccountId);
                Assert.Equal(line.BalanceAfter, balance.BookBalance);
                Assert.Equal(1, balance.Version);
                Assert.Equal(0, balance.HeldAmount);
            }
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER cstar2_fail_receipt ON idempotency_keys; DROP FUNCTION cstar2_fail_receipt();");
        }
        var recovered = await idempotency.ExecuteAsync("reverse-journal", key, request, 201,
            () => service.ReverseAsync(original.Id, request, "reversal-tests", CancellationToken.None), CancellationToken.None);
        Assert.Equal(original.Id, recovered.ReversesEntryId);
        Assert.Equal("audit-case", recovered.CaseId);
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync(row => row.AggregateId == recovered.EntryId));
    }

    [Fact]
    public async Task Repeated_account_lines_are_preserved_and_database_rejects_a_second_reversal()
    {
        var original = await SeedAsync(repeatedAccount: true);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reversed = await new PostingService(db).PostAsync(Reverse(original));
        Assert.Equal(3, reversed.Lines.Count);
        Assert.Equal("case-2", reversed.ReversalCaseId);
        Assert.Equal(original.ReferenceId, reversed.ReferenceId);
        var originalAgain = await db.JournalEntries.AsNoTracking().Include(row => row.Lines).SingleAsync(row => row.Id == original.Id);
        Assert.Equal(original.Description, originalAgain.Description);
        Assert.Equal(original.PostedAt, originalAgain.PostedAt);
        Assert.Equal(original.Lines.OrderBy(line => line.LineNo).Select(line => (line.Id, line.Amount, line.Direction, line.BalanceAfter)),
            originalAgain.Lines.OrderBy(line => line.LineNo).Select(line => (line.Id, line.Amount, line.Direction, line.BalanceAfter)));
        var duplicateId = Guid.NewGuid();
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO journal_entries (id, entry_type, reference_type, reference_id, hold_id, reverses_entry_id,
                reversal_reason, description, currency, total_amount, posted_at, business_date, correlation_id, created_by)
            SELECT {duplicateId}, entry_type, reference_type, reference_id, hold_id, reverses_entry_id,
                reversal_reason, description, currency, total_amount, posted_at, business_date, correlation_id, created_by
            FROM journal_entries WHERE id = {reversed.Id}
            """));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        var error = await Assert.ThrowsAsync<AppException>(() => new PostingService(db).PostAsync(Reverse(reversed)));
        Assert.Equal("ENTRY_NOT_REVERSIBLE", error.Code);
    }

    [Fact]
    public async Task Net_zero_account_reversal_credits_before_debits_and_keeps_unrelated_holds()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var accountId = Guid.NewGuid();
        db.LedgerAccounts.Add(new LedgerAccount { Id = accountId, AccountType = AccountType.CUSTOMER,
            Balance = new AccountBalance { AccountId = accountId } });
        await db.SaveChangesAsync();
        var original = await new PostingService(db).PostAsync(new JournalEntry
        {
            EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL", ReferenceId = Guid.NewGuid(),
            Description = "Net-zero adjustment", CorrelationId = "reversal-tests", CreatedBy = "Ledger.Tests",
            Lines = [new JournalLine { AccountId = accountId, Direction = JournalDirection.CREDIT, Amount = 40 },
                new JournalLine { AccountId = accountId, Direction = JournalDirection.DEBIT, Amount = 40 }]
        });
        var reversal = Reverse(original);
        reversal.Lines = reversal.Lines.OrderBy(line => line.Direction == JournalDirection.DEBIT ? 0 : 1).ToList();
        var reversed = await new PostingService(db).PostAsync(reversal);
        Assert.Equal(JournalDirection.CREDIT, reversed.Lines.Single(line => line.LineNo == 1).Direction);
        Assert.Equal(0, (await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == accountId)).BookBalance);
        var transfer = await SeedAsync();
        var source = transfer.Lines.Single(line => line.Direction == JournalDirection.DEBIT).AccountId;
        var sourceBalance = await db.AccountBalances.SingleAsync(row => row.AccountId == source);
        sourceBalance.HeldAmount = 20;
        var hold = new Hold { AccountId = source, Amount = 20, ReferenceId = Guid.NewGuid(),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), CorrelationId = "reversal-tests" };
        db.Holds.Add(hold);
        await db.SaveChangesAsync();
        await new PostingService(db).PostAsync(Reverse(transfer));
        var restored = await db.AccountBalances.AsNoTracking().SingleAsync(row => row.AccountId == source);
        Assert.Equal(100, restored.BookBalance);
        Assert.Equal(20, restored.HeldAmount);
        Assert.Equal(HoldStatus.Active, (await db.Holds.AsNoTracking().SingleAsync(row => row.Id == hold.Id)).Status);
    }

    [Fact]
    public async Task Reversal_works_with_runtime_role_without_journal_update_permissions()
    {
        var original = await SeedAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("CREATE ROLE reversal_runtime_test NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT");
        var grants = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "grant-ledger-runtime.sql"));
        await db.Database.ExecuteSqlRawAsync(grants.Replace(":\"runtime_role\"", "reversal_runtime_test"));
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET ROLE reversal_runtime_test");
            var reversal = await new ReverseService(db, new PostingService(db)).ReverseAsync(original.Id,
                new ReverseEntryRequest("Runtime reversal"), "runtime-test", CancellationToken.None);
            Assert.Equal(original.Id, reversal.ReversesEntryId);
            Assert.False(await db.Database.SqlQueryRaw<bool>("""
                SELECT has_table_privilege(current_user, 'journal_entries', 'UPDATE')
                    OR has_table_privilege(current_user, 'journal_entries', 'DELETE') AS "Value"
                """).SingleAsync());
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("RESET ROLE");
            await db.Database.CloseConnectionAsync();
        }
    }
}
