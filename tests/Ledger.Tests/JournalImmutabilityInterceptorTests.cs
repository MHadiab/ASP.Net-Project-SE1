using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Tests;

[Trait("Category", "Unit")]
public class JournalImmutabilityInterceptorTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Rejects_entry_and_line_mutations_before_any_pending_changes_are_saved(
        bool line, bool delete, bool asynchronous)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        Guid entryId;
        await using (var seed = new AppDbContext(options))
        {
            var entry = new JournalEntry { Description = "original" };
            entry.Lines.Add(new JournalLine { Amount = 10 });
            seed.JournalEntries.Add(entry);
            await seed.SaveChangesAsync();
            entryId = entry.Id;
        }
        await using (var db = new AppDbContext(options))
        {
            var entry = line || !delete
                ? await db.JournalEntries.Include(row => row.Lines).SingleAsync()
                : await db.JournalEntries.SingleAsync();
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            if (delete) db.Remove(line ? (object)entry.Lines.Single() : entry);
            else if (line) entry.Lines.Single().Amount = 20;
            else entry.Description = "changed";
            db.LedgerAccounts.Add(new LedgerAccount { Id = Guid.NewGuid() });

            if (asynchronous)
                await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            else
                Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        }
        await using var verify = new AppDbContext(options);
        var original = await verify.JournalEntries.Include(row => row.Lines).SingleAsync();
        Assert.Equal(entryId, original.Id);
        Assert.Equal("original", original.Description);
        Assert.Equal(10L, original.Lines.Single().Amount);
        Assert.False(await verify.LedgerAccounts.AnyAsync());
    }
}
