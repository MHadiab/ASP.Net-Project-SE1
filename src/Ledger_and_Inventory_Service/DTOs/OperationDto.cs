using System.Text.Json;

namespace Ledger_and_Inventory_Service.DTOs;

public record ReverseEntryRequest(string Reason, string? CaseId = null);
public record TransferOperationResponse(Guid TransferId, DateTimeOffset ObservedAt,
    string State, HoldResponse Hold, JournalEntryResponse? Capture, JournalEntryResponse? Reversal);
public record OperationInquiryResponse(string Operation, string IdempotencyKey, string Status,
    int HttpStatus, JsonElement Response, TransferOperationResponse? Transfer);
