using Ledger_and_Inventory_Service.Data;
using Ledger_and_Inventory_Service.Entities;
using Ledger_and_Inventory_Service.Enums;
using Ledger_and_Inventory_Service.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Ledger_and_Inventory_Service.Services;

public record StagingFundingRequest(Guid AccountId, long Amount, Guid OperationId);
public record StagingFundingResult(Guid EntryId, long EntryNumber, Guid AccountId, long Amount);

public class StagingFundingService(AppDbContext db, IPostingService posting, IdempotencyService idempotency)
{
    public async Task<StagingFundingResult> FundAsync(StagingFundingRequest request, CancellationToken ct = default)
    {
        if (request.AccountId == Guid.Empty || request.OperationId == Guid.Empty || request.Amount <= 0)
            throw new ArgumentException("AccountId, OperationId and a positive amount are required.");

        if (!await db.LedgerAccounts.AsNoTracking().AnyAsync(account =>
                account.Id == request.AccountId && account.AccountType == AccountType.CUSTOMER, ct))
            throw new InvalidOperationException("The S1 customer account must already exist in the ledger.");

        await SystemAccountSeed.EnsureAsync(db, ct);
        db.ChangeTracker.Clear();
        var issuanceId = await db.LedgerAccounts.AsNoTracking()
            .Where(account => account.SystemCode == SystemAccountCode.CASH_ISSUANCE)
            .Select(account => account.Id).SingleAsync(ct);

        return await idempotency.ExecuteAsync("staging-funding", request.OperationId.ToString(), request, 201, async () =>
        {
            var entry = await posting.PostAsync(new JournalEntry
            {
                EntryType = JournalEntryType.OPENING_BALANCE,
                ReferenceType = "MANUAL",
                ReferenceId = request.OperationId,
                Description = "Staging test account funding",
                Currency = "IRR",
                CorrelationId = request.OperationId.ToString(),
                CreatedBy = "staging-funding-operator",
                Lines =
                [
                    new JournalLine { AccountId = issuanceId, Direction = JournalDirection.DEBIT, Amount = request.Amount },
                    new JournalLine { AccountId = request.AccountId, Direction = JournalDirection.CREDIT, Amount = request.Amount }
                ]
            }, ct);
            return new StagingFundingResult(entry.Id, entry.EntryNumber, request.AccountId, request.Amount);
        }, ct);
    }
}
