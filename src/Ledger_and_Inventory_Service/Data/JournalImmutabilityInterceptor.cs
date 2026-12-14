using Ledger_and_Inventory_Service.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ledger_and_Inventory_Service.Data;

public sealed class JournalImmutabilityInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData, InterceptionResult<int> result)
    {
        Validate(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Validate(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Validate(DbContext? context)
    {
        if (context is null) return;
        context.ChangeTracker.DetectChanges();
        if (context.ChangeTracker.Entries().Any(entry =>
                entry.Entity is JournalEntry or JournalLine
                && entry.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException(
                "Posted journal entries and lines are immutable. Post a correcting entry instead.");
    }
}
