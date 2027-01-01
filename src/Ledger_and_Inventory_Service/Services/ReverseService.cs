using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Errors;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ledger_and_Inventory_Service.Services;

public class ReverseService(AppDbContext db, IPostingService posting)
{
    public async Task<JournalEntryResponse> ReverseAsync(Guid entryId, ReverseEntryRequest request,
        string correlationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 300 || request.CaseId?.Length > 128)
            throw new AppException("ERROR_VALIDATION", 400, "A reversal requires a reason (1–300 characters) and an optional case_id (maximum 128)");
        await using var owned = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var transaction = db.Database.CurrentTransaction!;
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({"reverse:" + entryId}, 0))", ct);
            var original = await db.JournalEntries.AsNoTracking().Include(entry => entry.Lines)
                .SingleOrDefaultAsync(entry => entry.Id == entryId, ct)
                ?? throw new AppException("NOT_FOUND", 404, "Journal entry not found");
            if (original.EntryType == JournalEntryType.REVERSAL)
                throw new AppException("ENTRY_NOT_REVERSIBLE", 409, "A reversal entry cannot be reversed");
            if (await db.JournalEntries.AnyAsync(entry => entry.ReversesEntryId == entryId, ct))
                throw new AppException("ENTRY_ALREADY_REVERSED", 409, "The entry has already been reversed");
            var reversed = await posting.PostAsync(new JournalEntry
            {
                EntryType = JournalEntryType.REVERSAL, ReversesEntryId = original.Id,
                ReversalReason = request.Reason, ReversalCaseId = request.CaseId,
                ReferenceType = original.ReferenceType, ReferenceId = original.ReferenceId,
                HoldId = original.HoldId, Currency = original.Currency, Description = request.Reason,
                CorrelationId = correlationId, CreatedBy = "reverse",
                Lines = original.Lines.OrderBy(line => line.Direction == JournalDirection.DEBIT ? 0 : 1)
                    .ThenBy(line => line.LineNo).Select(line => new JournalLine
                    {
                        AccountId = line.AccountId, Amount = line.Amount,
                        Direction = line.Direction == JournalDirection.DEBIT ? JournalDirection.CREDIT : JournalDirection.DEBIT
                    }).ToList()
            }, ct);
            if (owned is not null) await owned.CommitAsync(ct);
            return JournalService.Map(reversed);
        }
        catch
        {
            if (owned is not null && transaction.GetDbTransaction().Connection is not null)
            {
                try { await transaction.RollbackAsync(CancellationToken.None); }
                catch (InvalidOperationException) { }
            }
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
