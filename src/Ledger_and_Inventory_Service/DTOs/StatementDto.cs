namespace Ledger_and_Inventory_Service.DTOs;

public record StatementItemDto(
    Guid EntryId, long EntryNumber, DateTimeOffset PostedAt, string Direction,
    long Amount, long BalanceAfter, string EntryType, Guid? ReferenceId, string Description);

public record StatementResponse(
    Guid AccountId, DateTimeOffset From, DateTimeOffset To,
    MoneyDto OpeningBalance, MoneyDto ClosingBalance,
    IReadOnlyList<StatementItemDto> Items, string? NextCursor);
    
public record StatementQuery(string? From, string? To, int Limit = 50, string? Cursor = null);