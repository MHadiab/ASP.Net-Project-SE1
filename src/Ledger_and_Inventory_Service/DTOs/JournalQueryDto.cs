namespace Ledger_and_Inventory_Service.DTOs;

public record JournalQuery(
    string? From = null, string? To = null, string? EntryType = null,
    string? ReferenceId = null, string? AccountId = null, int Limit = 50,
    string? Cursor = null);

public record PagedJournalEntries(
    IReadOnlyList<JournalEntryResponse> Items, string? NextCursor);
