namespace Ledger_and_Inventory_Service.DTOs;

public record PostJournalLineRequest(Guid AccountId, string Direction, long Amount);
public record PostJournalEntryRequest(string EntryType, string ReferenceType, Guid? ReferenceId,
    string Description, string Currency, IReadOnlyList<PostJournalLineRequest> Lines);
