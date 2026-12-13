using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services;
using Ledger.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ledger.Tests;

[Trait("Category", "Integration")]
public class JournalImmutabilityTests(PostgresTestFixture fixture) : IClassFixture<PostgresTestFixture>
{
    private async Task<JournalEntry> SeedAsync(AppDbContext db)
    {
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
        return await new PostingService(db).PostAsync(Entry(source, destination));
    }

    private static JournalEntry Entry(Guid source, Guid destination) => new()
    {
        EntryType = JournalEntryType.ADJUSTMENT, ReferenceType = "MANUAL",
        Description = "immutable journal test", CorrelationId = "immutable-test", CreatedBy = "tests",
        Lines = new List<JournalLine>
        {
            new() { AccountId = source, Direction = JournalDirection.DEBIT, Amount = 10 },
            new() { AccountId = destination, Direction = JournalDirection.CREDIT, Amount = 10 }
        }
    };

    [Theory]
    [InlineData("UPDATE journal_entries SET description = 'changed'")]
    [InlineData("DELETE FROM journal_entries")]
    [InlineData("TRUNCATE journal_entries CASCADE")]
    [InlineData("UPDATE journal_lines SET amount = amount + 1")]
    [InlineData("DELETE FROM journal_lines")]
    [InlineData("TRUNCATE journal_lines CASCADE")]
    public async Task Database_rejects_raw_mutations_even_for_table_owner(string sql)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entry = await SeedAsync(db);
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("journal_immutable", error.ConstraintName);
        db.ChangeTracker.Clear();
        var persisted = await db.JournalEntries.Include(row => row.Lines).SingleAsync(row => row.Id == entry.Id);
        Assert.Equal("immutable journal test", persisted.Description);
        Assert.Equal(2, persisted.Lines.Count);
        Assert.All(persisted.Lines, line => Assert.Equal(10L, line.Amount));
    }

    [Fact]
    public async Task Bulk_operations_cannot_bypass_the_guard()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var entry = await SeedAsync(db);
        var update = await Assert.ThrowsAsync<PostgresException>(() => db.JournalEntries
            .Where(row => row.Id == entry.Id).ExecuteUpdateAsync(setters =>
                setters.SetProperty(row => row.Description, "changed")));
        var delete = await Assert.ThrowsAsync<PostgresException>(() => db.JournalLines
            .Where(row => row.EntryId == entry.Id).ExecuteDeleteAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, update.SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation, delete.SqlState);
    }

    [Fact]
    public async Task Runtime_role_can_post_but_has_no_journal_mutation_privileges()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var seed = await SeedAsync(db);
        const string role = "journal_runtime_test";
        await db.Database.ExecuteSqlRawAsync("CREATE ROLE journal_runtime_test NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT");
        var grants = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "grant-ledger-runtime.sql"));
        await db.Database.ExecuteSqlRawAsync(grants.Replace(":\"runtime_role\"", role));
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET ROLE journal_runtime_test");
            var accounts = seed.Lines.OrderBy(line => line.LineNo).Select(line => line.AccountId).ToArray();
            var posted = await new PostingService(db).PostAsync(Entry(accounts[0], accounts[1]));
            Assert.True(posted.EntryNumber > seed.EntryNumber);
            Assert.True(await db.Set<OutboxMessage>().AnyAsync(row => row.AggregateId == posted.Id));
            var privileges = await db.Database.SqlQueryRaw<bool>("""
                SELECT has_table_privilege(current_user, 'journal_entries', 'UPDATE')
                    OR has_table_privilege(current_user, 'journal_entries', 'DELETE')
                    OR has_table_privilege(current_user, 'journal_lines', 'UPDATE')
                    OR has_table_privilege(current_user, 'journal_lines', 'DELETE') AS "Value"
                """).SingleAsync();
            Assert.False(privileges);
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database
                .ExecuteSqlRawAsync("UPDATE journal_entries SET description = 'changed'"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("RESET ROLE");
            await db.Database.CloseConnectionAsync();
        }
    }
}
